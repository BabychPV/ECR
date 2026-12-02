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

/** Межа розміру файлу на клієнті — та сама, що стеля тіла на сервері (8 МБ). */
export const MaxPackageBytes = 8 * 1024 * 1024;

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

/** Напис виду зауваження (блокер, попередження, зауваження публікації). Ключі — літералами. */
export function issueKindText(kind: string): string {
  switch (kind) {
    case 'missingUnit':
      return t('templatePackage.issue.missingUnit');
    case 'missingMethodology':
      return t('templatePackage.issue.missingMethodology');
    case 'dependencyNotAccepted':
      return t('templatePackage.issue.dependencyNotAccepted');
    case 'permitGroupMemberNotAccepted':
      return t('templatePackage.issue.permitGroupMemberNotAccepted');
    case 'incompatibleDependency':
      return t('templatePackage.issue.incompatibleDependency');
    case 'dependencyInaccessible':
      return t('templatePackage.issue.dependencyInaccessible');
    case 'expressionInvalid':
      return t('templatePackage.issue.expressionInvalid');
    case 'structureInvalid':
      return t('templatePackage.issue.structureInvalid');
    case 'versionRenamed':
      return t('templatePackage.issue.versionRenamed');
    case 'additionsSkipped':
      return t('templatePackage.issue.additionsSkipped');
    case 'existingDiffers':
      return t('templatePackage.issue.existingDiffers');
    case 'inactiveEntriesSkipped':
      return t('templatePackage.issue.inactiveEntriesSkipped');
    case 'entryOrderNotPreserved':
      return t('templatePackage.issue.entryOrderNotPreserved');
    case 'expressionsNotChecked':
      return t('templatePackage.issue.expressionsNotChecked');
    case 'publishWillFail':
      return t('templatePackage.issue.publishWillFail');
    case 'packageWarning':
      return t('templatePackage.issue.packageWarning');
    case 'registryRulesValidatedOnApply':
      return t('templatePackage.issue.registryRulesValidatedOnApply');
    case 'permitInactiveItemsSkipped':
      return t('templatePackage.issue.permitInactiveItemsSkipped');
    case 'publishCheck':
      return t('templatePackage.issue.publishCheck');
    default:
      return kind;
  }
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

/** Напис причини несумісності за кодом (`код: пояснення`); невідомий код — `null`. Ключі — літералами. */
export function reasonCodeText(code: string): string | null {
  switch (code) {
    case 'dependencyInaccessible':
      return t('templatePackage.reason.dependencyInaccessible');
    case 'inactiveEntryRequired':
      return t('templatePackage.reason.inactiveEntryRequired');
    case 'entryValueUnitUnsupported':
      return t('templatePackage.reason.entryValueUnitUnsupported');
    case 'permitCategoryDiffers':
      return t('templatePackage.reason.permitCategoryDiffers');
    case 'permitChoiceCodeNotReproducible':
      return t('templatePackage.reason.permitChoiceCodeNotReproducible');
    case 'permitDefinitionInvalid':
      return t('templatePackage.reason.permitDefinitionInvalid');
    case 'permitDraftWithTables':
      return t('templatePackage.reason.permitDraftWithTables');
    case 'permitGroupMemberNotPublished':
      return t('templatePackage.reason.permitGroupMemberNotPublished');
    case 'permitGroupMemberUnknown':
      return t('templatePackage.reason.permitGroupMemberUnknown');
    case 'permitRegistryCodeMismatch':
      return t('templatePackage.reason.permitRegistryCodeMismatch');
    case 'permitRegistryExists':
      return t('templatePackage.reason.permitRegistryExists');
    case 'permitRegistryMissing':
    case 'permitTypeRegistryMissing':
      return t('templatePackage.reason.permitRegistryMissing');
    case 'permitRuleKindUnsupported':
      return t('templatePackage.reason.permitRuleKindUnsupported');
    case 'permitTypeDraftOpen':
      return t('templatePackage.reason.permitTypeDraftOpen');
    case 'permitTypeNotPublished':
      return t('templatePackage.reason.permitTypeNotPublished');
    case 'permitUnitMissing':
      return t('templatePackage.reason.permitUnitMissing');
    case 'registryRefersToPermitRegistry':
      return t('templatePackage.reason.registryRefersToPermitRegistry');
    default:
      return null;
  }
}

/** Частина причини несумісності: впізнаваний код (з локалізованим написом) і сирий текст сервера. */
export interface ReasonPart {
  readonly code: string | null;
  readonly text: string | null;
  readonly raw: string;
}

/**
 * Розбір причини `код: пояснення; код: пояснення`. Пояснення сервера написане розробником (не локалізоване): воно лишається
 * «сирим» і показується окремо як технічна подробиця, а людині віддається локалізований напис коду.
 */
export function reasonParts(reason: string | null): readonly ReasonPart[] {
  if (reason === null || reason.length === 0) return [];

  return reason
    .split('; ')
    .filter((part) => part.length > 0)
    .map((raw) => {
      const colon = raw.indexOf(':');
      const code = colon > 0 ? raw.slice(0, colon).trim() : raw.trim();
      const text = /^[A-Za-z][A-Za-z0-9]*$/.test(code) ? reasonCodeText(code) : null;

      return { code: text === null ? null : code, text, raw };
    });
}

/** Ім'я файлу експорту за замовчуванням, якщо сервер його не назвав. */
export function fallbackExportName(templateCode: string, version: string): string {
  return `${templateCode}-${version}.ecr-template.json`;
}
