import type { RoleView } from '@/api/types';
import { localized } from '@/shared/i18n/localized';

/**
 * Readable form of a role code (LUX AC-24): `LandApprover` → `Land approver`, `DataEntry` → `Data entry`.
 *
 * ⚠ Presentation only for roles without their own name: built-in roles have names in the seed, while a role created directly (with a code
 * instead of a name) would otherwise be shown as a raw code next to roles that have a human name. Abbreviations (`SSRS`) stay as they are.
 */
export function humanizeRoleCode(code: string): string {
  const words = code
    .replace(/([a-z0-9])([A-Z])/g, '$1 $2')
    .replace(/([A-Z]+)([A-Z][a-z])/g, '$1 $2')
    .split(/[\s_-]+/)
    .filter((word) => word.length > 0)
    .map((word) => (word === word.toUpperCase() && word.length > 1 ? word : word.toLowerCase()));

  const text = words.join(' ');
  return text.length === 0 ? code : text.charAt(0).toUpperCase() + text.slice(1);
}

/**
 * Role name in the interface language from `GET /api/v1/roles` (`RoleView.nameL10n` —
 * what `CreateRoleModal` writes). No name, or it merely repeats the code
 * (the seed puts `{"en":"<code>"}` on roles without a translation) — the readable form of the code.
 * The code itself is shown separately, small under the name (`RoleBrowser`).
 */
export function roleLabel(role: RoleView | undefined): string {
  const name = localized(role?.nameL10n);
  const code = role?.code ?? '';

  return name.length > 0 && name !== code ? name : humanizeRoleCode(code);
}
