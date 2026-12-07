import type { CurrentUserDto } from '@/api/types';
import { can } from '@/shared/session/useSession';

/**
 * Мова довідки й ознака «адміністратор» — без вмісту довідки.
 *
 * ⛔ Окремим модулем навмисно: кнопка в шапці (`app/HelpButton.tsx`) входить у
 * вхідний чанк кожного маршруту (`D-132`), а `guideContent.ts` тягне мапу всіх
 * знімків. Сюди — лише те, що потрібне кнопці.
 */
export const HelpLanguages = ['ru', 'en', 'kz'] as const;
export type HelpLanguage = (typeof HelpLanguages)[number];

/** Мова довідки з мови інтерфейсу; немає такої — `en`. */
export function helpLanguage(uiLanguage: string | undefined): HelpLanguage {
  const code = (uiLanguage ?? '').toLowerCase().slice(0, 2);
  // ⚠ Казахська в каталозі — `kz`, а ISO 639-1 — `kk`.
  if (code === 'kk') return 'kz';
  return (HelpLanguages as readonly string[]).includes(code) ? (code as HelpLanguage) : 'en';
}

/**
 * Права, з якими людина — адміністратор для довідки (бачить розділи `a01`–`a08`).
 *
 * ⚠ Права КЕРУВАННЯ, а не перегляду: `Template.View`, `Registry.View`,
 * `Calculation.View` мають і виконавці — для них розділ 7 «Справочные экраны»
 * (лише читання). Розділи `aNN` описують екрани з цими правами.
 * ⛔ Це не захист: довідка даних не містить, приховування — лише чистий зміст.
 */
export const HelpAdminPermissions = [
  'Security.ManageRoles',
  'System.ViewHealth',
  'System.ManageLocalization',
  'System.ManageNotifications',
  'Integration.Manage',
  'Period.Configure',
  'Template.Edit',
] as const;

export function isHelpAdmin(me: CurrentUserDto | undefined): boolean {
  return HelpAdminPermissions.some((permission) => can(me, permission));
}
