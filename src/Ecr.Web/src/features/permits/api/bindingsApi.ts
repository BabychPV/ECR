import { apiFetch } from '@/api/client';

import type {
  PermitBinding,
  PermitBindingPreview,
  PermitBindings,
  PermitPreviewParams,
  SavePermitBindingRequest,
} from './bindingsTypes';

/*
 * ⛔ The address of each action is written in full, not assembled from a helper: the guard
 * `Кожна_дія_сервера_має_споживача_в_інтерфейсі` looks for the literal `/api/v1/…` with the method next to it
 * (Permits, PM-09; the consumer — the «Permit binding» tab of the constructor, PM-11).
 */

/** Version bindings and the edit flag (`isEditable = false` for a published one). The `Template.View` right. */
export function listPermitBindings(templateVersionId: number): Promise<PermitBindings> {
  return apiFetch<PermitBindings>(`/api/v1/template-versions/${String(templateVersionId)}/permit-bindings`);
}

/** One binding by code. `404 ECR-PRM-0404` if the version has none. */
export function getPermitBinding(templateVersionId: number, code: string): Promise<PermitBinding> {
  return apiFetch<PermitBinding>(
    `/api/v1/template-versions/${String(templateVersionId)}/permit-bindings/${encodeURIComponent(code)}`,
  );
}

/**
 * Creates or replaces a draft binding (columns are replaced entirely). `409 ECR-PRM-4101` — the sheet table is occupied or the code
 * is taken; `422 ECR-PRM-0422` — the binding does not hold together (`details.caseKeys` — all cases). The `Template.Edit` right.
 */
export function savePermitBinding(
  templateVersionId: number,
  code: string,
  body: SavePermitBindingRequest,
): Promise<PermitBinding> {
  return apiFetch<PermitBinding>(
    `/api/v1/template-versions/${String(templateVersionId)}/permit-bindings/${encodeURIComponent(code)}`,
    {
      method: 'PUT',
      headers: { 'Content-Type': 'application/json' },
      body: JSON.stringify(body),
    },
  );
}

/** Deletes a draft binding together with its columns. `409 ECR-SCHM-0409` — the version has documents. */
export function deletePermitBinding(templateVersionId: number, code: string): Promise<void> {
  return apiFetch<void>(
    `/api/v1/template-versions/${String(templateVersionId)}/permit-bindings/${encodeURIComponent(code)}`,
    { method: 'DELETE' },
  );
}

/**
 * Sheet preview through the user's eyes: permit, columns with roles, rows from the permit, warnings. A permit not found is
 * a `200` with `permit.reasonIfNone`, not an error.
 */
export function previewPermitBinding(
  templateVersionId: number,
  code: string,
  params: PermitPreviewParams = {},
): Promise<PermitBindingPreview> {
  const query = new URLSearchParams();
  if (params.documentId !== undefined) query.set('documentId', String(params.documentId));
  if (params.periodKey !== undefined) query.set('periodKey', String(params.periodKey));
  if (params.facilityName) query.set('facilityName', params.facilityName);
  if (params.periodEnd) query.set('periodEnd', params.periodEnd);
  if (params.permitEntryId !== undefined) query.set('permitEntryId', String(params.permitEntryId));
  const path = `/api/v1/template-versions/${String(templateVersionId)}/permit-bindings/${encodeURIComponent(code)}/preview`;

  return apiFetch<PermitBindingPreview>(query.size > 0 ? `${path}?${query.toString()}` : path);
}
