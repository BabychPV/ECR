/**
 * Addresses of the Permits sections for the `features/permits` components.
 *
 * ⛔ Not `routes.adminPermits.path`: client layers go only downwards (`features ↛ app`,
 * `ClientLayerRulesTests`), so `features` does not import the route registry. The match of these addresses with
 * the registry is guarded by `app/__tests__/permitsRoutes.test.tsx`.
 */
export const PermitsPaths = {
  permits: '/admin/permits',
  types: '/admin/permits/types',
  lists: '/admin/permits/lists',
  groups: '/admin/permits/groups',
  bindings: '/admin/permits/bindings',
  nae: '/admin/permits/nae',
} as const;

/** Wizard for importing limits from Excel for a permit (NAE plan N5): `/admin/permits/:id/import`. */
export function permitImportPath(permitId: number): string {
  return `${PermitsPaths.permits}/${String(permitId)}/import`;
}

/** Address of the type editor by code (the code is letters, digits and `_`, but encoded just in case). */
export function typeEditorPath(code: string): string {
  return `${PermitsPaths.types}/${encodeURIComponent(code)}`;
}
