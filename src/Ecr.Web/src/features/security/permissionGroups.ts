import type { PermissionCatalogItem, RoleView } from '@/api/types';
import { hasText, t } from '@/shared/i18n';

/**
 * Permissions grouped by domain for the collapsible groups of a role (UI-37, mockup
 * `screens-ops.js` `paintDetail`: «Documents · 4 of 9 granted · 1 dangerous»).
 *
 * ⚠ The group is the `PermissionCatalogItem.group` field from `GET /permissions`, not a
 * code prefix parsed here: the server already says where a permission belongs, and a second
 * grouping source would diverge from the first at the very first permission with a different
 * prefix.
 */
export interface PermissionGroup {
  readonly group: string;
  readonly items: readonly PermissionCatalogItem[];
}

/** Groups in order of first appearance in the catalogue (the page already sorts the catalogue by code). */
export function groupPermissions(catalog: readonly PermissionCatalogItem[]): PermissionGroup[] {
  const byGroup = new Map<string, PermissionCatalogItem[]>();

  for (const item of catalog) {
    const list = byGroup.get(item.group);
    if (list === undefined) byGroup.set(item.group, [item]);
    else list.push(item);
  }

  return [...byGroup.entries()].map(([group, items]) => ({ group, items }));
}

/**
 * Whether the role has the permission.
 *
 * ⚠ A union of two fields, not just `permissions`: `RoleView` returns
 * dangerous permissions also as a separate list (ФВ-6.12, `D-40`), and a role for which the
 * server named a permission only there must not be shown as "not granted".
 */
export function roleHas(role: RoleView, code: string): boolean {
  return role.permissions.includes(code) || role.dangerousPermissions.includes(code);
}

/** Catalogue key for the permission domain name. */
export function permissionGroupKey(group: string): string {
  return `security.domain.${group}`;
}

/**
 * Domain name in the interface language; no string — the group code itself.
 *
 * ⛔ Not `⟦security.domain.X⟧`: the group comes from the server, and a new group
 * will appear before the row in `09-seed.sql` — the same choice as in
 * `permissionLabel.ts`.
 */
export function permissionGroupLabel(group: string): string {
  const key = permissionGroupKey(group);

  return hasText(key) ? t(key) : group;
}
