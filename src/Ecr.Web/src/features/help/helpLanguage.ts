import type { CurrentUserDto } from '@/api/types';
import { can } from '@/shared/session/useSession';

/**
 * The help language and the "administrator" flag — without the help content.
 *
 * ⛔ A separate module deliberately: the header button (`app/HelpButton.tsx`) is part of
 * the entry chunk of every route (`D-132`), while `guideContent.ts` pulls the map of all
 * screenshots. Only what the button needs goes here.
 */
export const HelpLanguages = ['ru', 'en', 'kz'] as const;
export type HelpLanguage = (typeof HelpLanguages)[number];

/** The help language from the interface language; none — `en`. */
export function helpLanguage(uiLanguage: string | undefined): HelpLanguage {
  const code = (uiLanguage ?? '').toLowerCase().slice(0, 2);
  // ⚠ Kazakh in the catalog is `kz`, while ISO 639-1 is `kk`.
  if (code === 'kk') return 'kz';
  return (HelpLanguages as readonly string[]).includes(code) ? (code as HelpLanguage) : 'en';
}

/**
 * The help page title in its own language (`help.title` in the seed): a language pinned by the URL (`/help/ru/…`) may
 * differ from the interface language, and the interface catalog would then give a title in a language other than the help text.
 */
export const HelpTitles: Readonly<Record<HelpLanguage, string>> = { ru: 'Справка', en: 'Help', kz: 'Анықтама' };

/** The administrator group name in the help language (`help.adminGroup` in the seed): language from the URL ≠ interface language — fx-live-b70-meds. */
export const HelpAdminGroups: Readonly<Record<HelpLanguage, string>> = { ru: 'Для администраторов', en: 'For administrators', kz: 'Әкімшілерге' };

/**
 * Rights with which a person is an administrator for help (sees sections `a01`–`a08`).
 *
 * ⚠ MANAGE rights, not view: `Template.View`, `Registry.View`,
 * `Calculation.View` are also held by performers — for them section 7 "Reference screens"
 * (read-only). The `aNN` sections describe screens with these rights.
 * ⛔ This is not protection: the help contains no data, hiding only makes the contents clean.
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
