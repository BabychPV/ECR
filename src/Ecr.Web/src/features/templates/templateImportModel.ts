import type { components } from '@/api/schema';
import { t } from '@/shared/i18n';
import type { TemplateImportReport, TemplateImportRequest } from './templatePackageApi';

/** Залежність звіту плану імпорту (довідник, тип чи група дозволів). */
export type ImportDependency = components['schemas']['TemplateImportDependencyDto'];

/** Зауваження плану. */
export type ImportIssue = components['schemas']['TemplateImportIssueDto'];

/** Згоди на залежності в запиті. */
export type ImportAccept = components['schemas']['TemplateImportAcceptDto'];

/** Пакет в тілі запиту. */
export type ImportPackage = TemplateImportRequest['package'];

/** Межа розміру файлу на клієнті — та сама, що стеля тіла на сервері (32 МБ; D-588, було 8 МБ). */
export const MaxPackageBytes = 32 * 1024 * 1024;

/** Назва формату пакета (поле `format`). */
export const PackageFormat = 'ecr-template-package';

/** Вид залежності. */
export type DependencyKind = 'registry' | 'permitType' | 'permitGroup';

/** Дія, на яку потрібна згода: створити відсутнє чи додати відсутнє в наявне. */
export type DependencyAction = 'create' | 'extend';

/** Залежність, на яку людина дає (чи не дає) згоду. Ключ — `kind:CODE`, стабільний між повторними планами. */
export interface DependencyChoice {
  readonly key: string;
  readonly kind: DependencyKind;
  readonly code: string;
  readonly action: DependencyAction;
  readonly dependency: ImportDependency;
}

/** Результат розбору файлу: пакет або причина відмови (ключ напису). */
export type ParsedPackage =
  | { readonly ok: true; readonly package: ImportPackage }
  | { readonly ok: false; readonly reason: 'tooLarge' | 'notJson' | 'notPackage' };

/**
 * Розбір файлу пакета на клієнті. Вміст нікуди не надсилається: його читає лише ця функція, а далі — лише запит імпорту.
 *
 * ⚠ Перевіряється лише «схоже на пакет»: справжню перевірку формату, версії й меж робить сервер (`422`).
 */
export function parsePackageText(text: string, sizeBytes: number): ParsedPackage {
  if (sizeBytes > MaxPackageBytes) return { ok: false, reason: 'tooLarge' };

  let value: unknown;
  try {
    value = JSON.parse(text);
  } catch {
    return { ok: false, reason: 'notJson' };
  }

  if (
    typeof value !== 'object' ||
    value === null ||
    Array.isArray(value) ||
    (value as Record<string, unknown>)['format'] !== PackageFormat
  ) {
    return { ok: false, reason: 'notPackage' };
  }

  return { ok: true, package: value as ImportPackage };
}

/** Напис причини відмови розбору файлу. Ключі — літералами (сторож каталогу). */
export function parseFailureText(reason: 'tooLarge' | 'notJson' | 'notPackage'): string {
  switch (reason) {
    case 'tooLarge':
      return t('templatePackage.fileTooLarge');
    case 'notJson':
      return t('templatePackage.fileNotJson');
    case 'notPackage':
      return t('templatePackage.fileNotPackage');
  }
}

function choiceOf(kind: DependencyKind, dependency: ImportDependency): DependencyChoice | null {
  if (dependency.ownedBy !== undefined && dependency.ownedBy !== null) return null;

  if (dependency.status === 'missing') {
    return { key: `${kind}:${dependency.code}`, kind, code: dependency.code, action: 'create', dependency };
  }

  // ⚠ «differs» без `additions` — лише розбіжності наявного: додавати нічого, згоди не питаємо.
  if (dependency.status === 'differs' && dependency.additions !== null && dependency.additions.total > 0) {
    return { key: `${kind}:${dependency.code}`, kind, code: dependency.code, action: 'extend', dependency };
  }

  return null;
}

/** Залежності, що мають власний прапорець згоди (власні довідники типів і груп дозволів — ні). */
export function choicesOf(report: TemplateImportReport): readonly DependencyChoice[] {
  return [
    ...report.registries.map((d) => choiceOf('registry', d)),
    ...report.permitTypes.map((d) => choiceOf('permitType', d)),
    ...report.permitGroups.map((d) => choiceOf('permitGroup', d)),
  ].filter((choice): choice is DependencyChoice => choice !== null);
}

/**
 * Згоди запиту з відмічених прапорців.
 *
 * ⚠ Групи дозволів — під переліками ТИПІВ дозволів: окремих переліків формат запиту не має (контракт сервера).
 */
export function acceptOf(choices: readonly DependencyChoice[], selected: ReadonlySet<string>): ImportAccept {
  const pick = (kinds: readonly DependencyKind[], action: DependencyAction): string[] =>
    choices
      .filter((c) => selected.has(c.key) && c.action === action && kinds.includes(c.kind))
      .map((c) => c.code);

  return {
    createRegistries: pick(['registry'], 'create'),
    extendRegistries: pick(['registry'], 'extend'),
    createPermitTypes: pick(['permitType', 'permitGroup'], 'create'),
    extendPermitTypes: pick(['permitType', 'permitGroup'], 'extend'),
  };
}

/** Канонічний ключ згод: зміна вибору знецінює звіт, отриманий для іншого. */
export function acceptKey(accept: ImportAccept): string {
  const sorted = (list: readonly string[] | null): string => [...(list ?? [])].sort().join(',');

  return [
    sorted(accept.createRegistries),
    sorted(accept.extendRegistries),
    sorted(accept.createPermitTypes),
    sorted(accept.extendPermitTypes),
  ].join('|');
}

/** Що потрібне шаблону, але не відмічено. */
export interface UnmetRequirement {
  readonly choice: DependencyChoice;
  /** Де саме шаблону потрібна залежність (колонки, правила). */
  readonly requiredBy: readonly string[];
  /** Чого саме бракує в наявній залежності (порожньо — залежності немає зовсім). */
  readonly requiredAdditions: readonly string[];
}

/** Залежності, без яких шаблон не працює, а згоди на них немає: сервер однаково відмовить (`dependencyNotAccepted`). */
export function unmetRequirements(
  choices: readonly DependencyChoice[],
  selected: ReadonlySet<string>,
): readonly UnmetRequirement[] {
  return choices
    .filter((choice) => !selected.has(choice.key))
    .filter((choice) =>
      choice.action === 'create' ? choice.dependency.required : choice.dependency.requiredAdditions.length > 0,
    )
    .map((choice) => ({
      choice,
      requiredBy: choice.dependency.requiredBy,
      requiredAdditions: choice.dependency.requiredAdditions,
    }));
}

/** Причина, з якої «Імпортувати» вимкнено. */
export type ImportBlockReason =
  | { readonly kind: 'checking' }
  | { readonly kind: 'unmet'; readonly unmet: readonly UnmetRequirement[] }
  | { readonly kind: 'blockers'; readonly count: number }
  | { readonly kind: 'unchanged' }
  | { readonly kind: 'missingPermissions'; readonly permissions: readonly string[] };

/**
 * Чи можна натиснути «Імпортувати» і що заважає.
 *
 * ⛔ Звіт має стосуватися ПОТОЧНОГО вибору (`reportKey === currentKey`): підтверджувати людина мусить те, що бачила.
 * Права тут — лише підказка (сервер перевіряє сам).
 */
export function importBlockReasons(args: {
  readonly report: TemplateImportReport | null;
  readonly reportKey: string | null;
  readonly currentKey: string;
  readonly pending: boolean;
  readonly choices: readonly DependencyChoice[];
  readonly selected: ReadonlySet<string>;
}): readonly ImportBlockReason[] {
  const { report, reportKey, currentKey, pending, choices, selected } = args;
  const reasons: ImportBlockReason[] = [];

  const unmet = unmetRequirements(choices, selected);
  if (unmet.length > 0) reasons.push({ kind: 'unmet', unmet });

  if (report === null || reportKey !== currentKey || pending) {
    reasons.push({ kind: 'checking' });
    return reasons;
  }

  if (report.outcome === 'unchanged') reasons.push({ kind: 'unchanged' });

  // ⚠ Нестачу згод показує `unmet` (з колонками); блокери сервера без неї — окремо, щоб причину не дублювати.
  const otherBlockers = report.blockers.filter((b) => b.kind !== 'dependencyNotAccepted');
  if (otherBlockers.length > 0 || (unmet.length === 0 && report.blockers.length > 0)) {
    reasons.push({ kind: 'blockers', count: unmet.length === 0 ? report.blockers.length : otherBlockers.length });
  }

  const missing = report.missingPermissions ?? [];
  if (missing.length > 0) reasons.push({ kind: 'missingPermissions', permissions: missing });

  return reasons;
}

/** Власник вкладеного довідника: `permitType КОД` → ключ `permitType:КОД`. */
export function ownerKey(ownedBy: string): string {
  const [kind, ...rest] = ownedBy.split(' ');

  return `${kind ?? ''}:${rest.join(' ')}`;
}

/** Довідники, що належать типам і групам дозволів, — за ключем власника. */
export function ownedRegistries(report: TemplateImportReport): ReadonlyMap<string, readonly ImportDependency[]> {
  const map = new Map<string, ImportDependency[]>();
  for (const registry of report.registries) {
    if (registry.ownedBy === undefined || registry.ownedBy === null) continue;
    const key = ownerKey(registry.ownedBy);
    map.set(key, [...(map.get(key) ?? []), registry]);
  }

  return map;
}

/** Причина несумісності залежності (ключ каталогу й параметри від сервера). */
export type ImportReason = components['schemas']['TemplateImportReasonDto'];

/** Напис місця (`header`, `table:T`, `list:T.F`, `group`) — з каталогу. Ключі — літералами. */
function whereText(token: string): string {
  if (token === 'header') return t('templatePackage.where.header');
  if (token === 'group') return t('templatePackage.where.group');
  if (token.startsWith('table:')) return t('templatePackage.where.table', { code: token.slice('table:'.length) });
  if (token.startsWith('list:')) return t('templatePackage.where.list', { code: token.slice('list:'.length) });

  return token;
}

/** Напис виду залежності (`registry`, `permitType`, `permitGroup`). Ключі — літералами. */
function kindNounText(kind: string): string {
  switch (kind) {
    case 'registry':
      return t('templatePackage.kindNoun.registry');
    case 'permitType':
      return t('templatePackage.kindNoun.permitType');
    case 'permitGroup':
      return t('templatePackage.kindNoun.permitGroup');
    default:
      return kind;
  }
}

/** Ознака «неактивне» у переліку розбіжностей (`… (inactive)`) — локалізованим словом. */
function itemsText(items: string): string {
  return items.split(', ').map((item) => (item.endsWith(' (inactive)') ? `${item.slice(0, -' (inactive)'.length)} ${t('templatePackage.itemInactive')}` : item)).join(', ');
}

/**
 * Параметри тексту з сервера: дані (коди, лічильники) лишаються як є; службові токени (`kind`, `where`, `items`) — словами
 * з каталогу, щоб у ru/kz жодне слово не лишилося англійським чи українським.
 */
export function localizedParams(params: Readonly<Record<string, string>> | null | undefined): Record<string, string> {
  const result: Record<string, string> = {};
  for (const [key, value] of Object.entries(params ?? {})) {
    result[key] = key === 'kind' ? kindNounText(value) : key === 'where' ? whereText(value) : key === 'items' ? itemsText(value) : value;
  }

  return result;
}

/**
 * Текст зауваження (блокера, попередження, зауваження публікації) із каталогу за `messageKey` і `params` сервера.
 *
 * ⚠ Без ключа (старий сервер) лишається запасний `detail` — не локалізований, але нічого не губиться.
 */
export function issueText(issue: ImportIssue): string {
  const key = issue.messageKey;
  if (key === undefined || key === null || key.length === 0) return issue.detail;

  return t(key, localizedParams(issue.params));
}

/** Текст причини несумісності із каталогу за ключем і параметрами сервера. */
export function reasonText(reason: ImportReason): string {
  return t(reason.messageKey, localizedParams(reason.params));
}

/** Текст валідатора іншої підсистеми (ручний шлях типу дозволу), який причина несе параметром `message`; інакше `null`. */
export function foreignMessageOf(reason: ImportReason): string | null {
  const message = reason.params['message'];

  return message === undefined || message.length === 0 ? null : message;
}

/** Напис статусу залежності. Ключі — літералами. */
export function dependencyStatusText(status: string): string {
  switch (status) {
    case 'same':
      return t('templatePackage.status.same');
    case 'missing':
      return t('templatePackage.status.missing');
    case 'differs':
      return t('templatePackage.status.differs');
    case 'incompatible':
      return t('templatePackage.status.incompatible');
    case 'inaccessible':
      return t('templatePackage.status.inaccessible');
    default:
      return status;
  }
}

/** Ім'я файлу експорту за замовчуванням, якщо сервер його не назвав. */
export function fallbackExportName(templateCode: string, version: string): string {
  return `${templateCode}-${version}.ecr-template.json`;
}
