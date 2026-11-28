import type { RoleView } from '@/api/types';
import { localized } from '@/shared/i18n/localized';

/**
 * Читабельний вигляд коду ролі (LUX AC-24): `LandApprover` → `Land approver`, `DataEntry` → `Data entry`.
 *
 * ⚠ Лише подання для ролей без власної назви: вбудовані ролі мають назви в сіді, а роль, створену напряму (з кодом
 * замість назви), інакше показали б сирим кодом поруч із ролями, що мають людську назву. Абревіатури (`SSRS`) лишаються.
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
 * Назва ролі мовою інтерфейсу з `GET /api/v1/roles` (`RoleView.nameL10n` —
 * те, що пише `CreateRoleModal`). Немає назви або вона просто повторює код
 * (сід кладе `{"en":"<код>"}` ролям без перекладу) — читабельний вигляд коду.
 * Сам код показується окремо, дрібно під назвою (`RoleBrowser`).
 */
export function roleLabel(role: RoleView | undefined): string {
  const name = localized(role?.nameL10n);
  const code = role?.code ?? '';

  return name.length > 0 && name !== code ? name : humanizeRoleCode(code);
}
