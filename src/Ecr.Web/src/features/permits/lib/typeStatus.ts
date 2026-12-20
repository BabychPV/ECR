/** Permit type state in the DTO (`PermitTypeDto.status` / `PermitTypeListItemDto.status`). */
export const PermitTypeStatus = { Draft: 'Draft', Published: 'Published' } as const;

/**
 * The type was never published (`status = Draft`). This is how the server decides whether a type can be deleted
 * (`DeletePermitTypeHandler`: not `Draft` → `ECR-PRM-4094`).
 *
 * ⛔ Not `version === 0`: for a never-published type the server returns `version = 1` (the future first),
 * so the version number does not distinguish a draft from a published one.
 */
export function isNeverPublished(type: { readonly status: string }): boolean {
  return type.status === PermitTypeStatus.Draft;
}

/** The type has a published version (an open draft of a new version does not change the status: it stays `Published`). */
export function hasPublishedVersion(type: { readonly status: string }): boolean {
  return type.status === PermitTypeStatus.Published;
}
