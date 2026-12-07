import { matchPath } from 'react-router-dom';
import type { CurrentUserDto } from '@/api/types';
import { isHelpAdmin, type HelpLanguage } from '@/features/help/helpLanguage';
import { routes, type RouteEntry } from './routes';

/**
 * Розділ довідки (`docs/user/guide/<мова>/<розділ>.md#<якір>`) для маршруту.
 *
 * ⛔ ОДНА мапа на всі мови: імена файлів і нумерація заголовків дзеркальні
 * (`docs/user/guide/README.md`), а якір будується з номера («## 4.13.» → `s4-13`,
 * `features/help/markdown.ts`).
 *
 * `admin` — розділ для адміністратора; `user` — що відкрити людині без адмін-прав
 * на тому самому екрані (довідникові екрани в режимі перегляду — розділ 7). Немає
 * `user` — відкривається зміст (`index`).
 */
export interface HelpTarget {
  section: string;
  anchor?: string;
}

interface HelpRule {
  route: RouteEntry;
  admin?: HelpTarget;
  user?: HelpTarget;
}

const doc = (anchor?: string): HelpTarget => ({ section: '04-dokument', ...(anchor ? { anchor } : {}) });
const a = (section: string, anchor?: string): HelpTarget => ({ section, ...(anchor ? { anchor } : {}) });

/**
 * ⚠ Порядок важливий лише там, де шлях одного запису — префікс іншого; тут
 * зіставлення ТОЧНЕ (`matchPath` з `end: true`), тож перший збіг і є єдиним.
 */
const Rules: readonly HelpRule[] = [
  { route: routes.home, user: a('03-dokumenty') },
  { route: routes.changePassword, user: a('01-vhod', 's1-4') },
  { route: routes.documentDetail, user: doc() },
  { route: routes.documentResults, user: doc('s4-21') },
  { route: routes.myGroups, user: a('06-zadachi-i-gruppy', 's6-2') },

  { route: routes.adminTemplates, admin: a('a02-shablony'), user: a('07-spravochniki', 's7-1') },
  { route: routes.adminTemplateSection, admin: a('a08-detali-i-svyazi', 'sa8-4'), user: a('07-spravochniki', 's7-1') },
  { route: routes.adminTemplateVersion, admin: a('a08-detali-i-svyazi', 'sa8-4'), user: a('07-spravochniki', 's7-1') },
  { route: routes.adminTemplateVersionRelations, admin: a('a08-detali-i-svyazi', 'sa8-3'), user: a('07-spravochniki', 's7-1') },
  { route: routes.adminRegistries, admin: a('a03-redaktirovanie-spravochnikov', 'sa3-1'), user: a('07-spravochniki', 's7-2') },
  { route: routes.adminRegistryData, admin: a('a08-detali-i-svyazi', 'sa8-6'), user: a('07-spravochniki', 's7-2') },
  { route: routes.adminRegistryDefinition, admin: a('a08-detali-i-svyazi', 'sa8-6'), user: a('07-spravochniki', 's7-2') },
  { route: routes.adminRegistryComposition, admin: a('a08-detali-i-svyazi', 'sa8-6'), user: a('07-spravochniki', 's7-2') },
  { route: routes.adminRegistryImpact, admin: a('a08-detali-i-svyazi', 'sa8-6'), user: a('07-spravochniki', 's7-2') },
  { route: routes.adminPermits, admin: a('a03-redaktirovanie-spravochnikov', 'sa3-2'), user: a('07-spravochniki', 's7-3') },
  { route: routes.adminPermitTypes, admin: a('a08-detali-i-svyazi', 'sa8-7'), user: a('07-spravochniki', 's7-3') },
  { route: routes.adminPermitTypeEditor, admin: a('a08-detali-i-svyazi', 'sa8-7'), user: a('07-spravochniki', 's7-3') },
  { route: routes.adminPermitLists, admin: a('a08-detali-i-svyazi', 'sa8-7'), user: a('07-spravochniki', 's7-3') },
  { route: routes.adminPermitGroups, admin: a('a08-detali-i-svyazi', 'sa8-7'), user: a('07-spravochniki', 's7-3') },
  { route: routes.adminPermitBindings, admin: a('a08-detali-i-svyazi', 'sa8-7'), user: a('07-spravochniki', 's7-3') },
  { route: routes.adminPermitBinding, admin: a('a08-detali-i-svyazi', 'sa8-7'), user: a('07-spravochniki', 's7-3') },
  { route: routes.adminPermitNae, admin: a('a08-detali-i-svyazi', 'sa8-7'), user: a('07-spravochniki', 's7-3') },
  { route: routes.adminPermit, admin: a('a08-detali-i-svyazi', 'sa8-7'), user: a('07-spravochniki', 's7-3') },
  { route: routes.adminPermitImport, admin: a('a08-detali-i-svyazi', 'sa8-7'), user: a('07-spravochniki', 's7-3') },
  { route: routes.adminMethodologies, admin: a('a03-redaktirovanie-spravochnikov', 'sa3-3'), user: a('07-spravochniki', 's7-4') },
  { route: routes.adminMethodologyVersions, admin: a('a03-redaktirovanie-spravochnikov', 'sa3-3'), user: a('07-spravochniki', 's7-4') },
  { route: routes.adminMethodologyScript, admin: a('a03-redaktirovanie-spravochnikov', 'sa3-3'), user: a('07-spravochniki', 's7-4') },
  { route: routes.adminExpressions, admin: a('a03-redaktirovanie-spravochnikov', 'sa3-4'), user: a('07-spravochniki', 's7-5') },
  { route: routes.adminUnits, admin: a('a03-redaktirovanie-spravochnikov', 'sa3-5'), user: a('07-spravochniki', 's7-6') },
  { route: routes.adminGasComposition, admin: a('a03-redaktirovanie-spravochnikov', 'sa3-6'), user: a('07-spravochniki') },
  { route: routes.adminSources, admin: a('a04-istochniki-i-dannye', 'sa4-1') },
  { route: routes.adminMapping, admin: a('a04-istochniki-i-dannye', 'sa4-2') },
  { route: routes.adminPiData, admin: a('a04-istochniki-i-dannye', 'sa4-3') },
  { route: routes.adminPipeline, admin: a('a04-istochniki-i-dannye', 'sa4-4') },
  { route: routes.adminDependencyGraph, admin: a('a04-istochniki-i-dannye', 'sa4-5'), user: a('09-svyazi-i-zavisimosti') },
  { route: routes.adminReportDatasets, admin: a('a04-istochniki-i-dannye', 'sa4-6') },
  { route: routes.adminReportDataset, admin: a('a08-detali-i-svyazi', 'sa8-8') },
  { route: routes.adminSecurity, admin: a('a05-bezopasnost') },
  { route: routes.adminJobs, admin: a('a06-ekspluatatsiya', 'sa6-1') },
  { route: routes.adminAudit, admin: a('a06-ekspluatatsiya', 'sa6-2') },
  { route: routes.adminConsistency, admin: a('a06-ekspluatatsiya', 'sa6-3') },
  { route: routes.adminHealth, admin: a('a06-ekspluatatsiya', 'sa6-4') },
  { route: routes.adminNotifications, admin: a('a07-uvedomleniya-i-stroki', 'sa7-1') },
  { route: routes.adminUiStrings, admin: a('a07-uvedomleniya-i-stroki', 'sa7-2') },
  { route: routes.adminCampaign, admin: a('a01-proekty-i-kampaniya', 'sa1-2') },
  { route: routes.projects, admin: a('a01-proekty-i-kampaniya', 'sa1-1') },
  { route: routes.projectDetail, admin: a('a08-detali-i-svyazi', 'sa8-5') },
  { route: routes.projectPeriods, admin: a('a08-detali-i-svyazi', 'sa8-5') },
  { route: routes.projectTemplates, admin: a('a08-detali-i-svyazi', 'sa8-5') },
  { route: routes.projectLifecycle, admin: a('a08-detali-i-svyazi', 'sa8-5') },
  { route: routes.projectGeneral, admin: a('a08-detali-i-svyazi', 'sa8-5') },
];

const Index: HelpTarget = { section: 'index' };

/** Розділ довідки для шляху; без збігу — зміст. */
export function helpTargetFor(pathname: string, isAdmin: boolean): HelpTarget {
  const rule = Rules.find((candidate) => matchPath({ path: candidate.route.path, end: true }, pathname) !== null);
  if (rule === undefined) return Index;
  return (isAdmin ? (rule.admin ?? rule.user) : rule.user) ?? Index;
}

/** Адреса сторінки довідки: `/help/<мова>/<розділ>#<якір>`. */
export function helpHref(lang: HelpLanguage, target: HelpTarget): string {
  const path = routes.help.path.replace(':lang', lang).replace(':section', target.section);
  return target.anchor === undefined ? path : `${path}#${target.anchor}`;
}

/**
 * Адреса довідки для кнопки в шапці: мова, поточний шлях і права людини.
 * ⚠ Кличе сторінка довідки за `?from=` від кнопки (`HelpButton.tsx`): мапа живе в
 * лінивому чанку сторінки, не у вхідному (`D-132`).
 */
export function helpHrefFor(lang: HelpLanguage, pathname: string, me: CurrentUserDto | undefined): string {
  return helpHref(lang, helpTargetFor(pathname, isHelpAdmin(me)));
}

/** Для тестів: усі цілі мапи (перевірка, що кожен файл і якір існують). */
export const HelpRules: readonly HelpRule[] = Rules;
