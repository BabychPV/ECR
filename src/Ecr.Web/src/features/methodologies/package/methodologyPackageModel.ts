import type { MethodologyDto } from '@/api/types';
import { currentScriptVersion, scriptVersions, todayIso } from '@/features/methodologies/newVersionEngine';
import { t } from '@/shared/i18n';
import type { MethodologyImportItem, MethodologyImportRequest, MethodologyPackageIssue } from './methodologyPackageApi';

/** Пакет в тілі запиту імпорту. */
export type MethodologyPackage = NonNullable<MethodologyImportRequest['package']>;

/** Межа розміру файлу на клієнті — та сама, що стеля тіла на сервері. */
export const MaxPackageBytes = 32 * 1024 * 1024;

/** Назва формату пакета (поле `format`). */
export const PackageFormat = 'ecr-methodology-package';

/** Версія формату, яку приймає імпорт. */
export const PackageVersion = 2;

/** Найбільше методологій в одному пакеті (та сама межа на сервері). */
export const MaxMethodologies = 200;

/** Причина, з якої файл не годиться ще до запиту на сервер. */
export type PackageRefusal = 'tooLarge' | 'notJson' | 'notPackage' | 'legacy' | 'newer' | 'empty';

/** Результат розбору файлу. */
export type ParsedPackage =
  | { readonly ok: true; readonly package: MethodologyPackage }
  | { readonly ok: false; readonly reason: PackageRefusal };

/**
 * Розбір файлу пакета на клієнті: розмір, JSON, формат і версія. Вміст нікуди не надсилається, крім запиту імпорту.
 *
 * ⚠ Тут лише «схоже на пакет»: справжню перевірку вмісту робить сервер, і її результат — звіт плану.
 */
export function parsePackageText(text: string, sizeBytes: number): ParsedPackage {
  if (sizeBytes > MaxPackageBytes) return { ok: false, reason: 'tooLarge' };

  let value: unknown;
  try {
    value = JSON.parse(text);
  } catch {
    return { ok: false, reason: 'notJson' };
  }

  if (typeof value !== 'object' || value === null || Array.isArray(value)) return { ok: false, reason: 'notPackage' };

  const record = value as Record<string, unknown>;
  const version = record['version'];
  if (record['format'] !== PackageFormat || typeof version !== 'number') return { ok: false, reason: 'notPackage' };
  if (version < PackageVersion) return { ok: false, reason: 'legacy' };
  if (version > PackageVersion) return { ok: false, reason: 'newer' };

  const methodologies = record['methodologies'];
  if (!Array.isArray(methodologies) || methodologies.length === 0) return { ok: false, reason: 'empty' };

  return { ok: true, package: value as MethodologyPackage };
}

/** Текст відмови файлу. */
export function refusalText(reason: PackageRefusal): string {
  switch (reason) {
    case 'tooLarge':
      return t('methodologyPackage.fileTooLarge');
    case 'notJson':
      return t('methodologyPackage.fileNotJson');
    case 'notPackage':
      return t('methodologyPackage.fileNotPackage');
    case 'legacy':
      return t('methodologyPackage.fileLegacy');
    case 'newer':
      return t('methodologyPackage.fileNewer');
    case 'empty':
      return t('methodologyPackage.fileEmpty');
  }
}

type ListedVersion = MethodologyDto['versions'][number];

/** Версії методології, які можна вивантажити з переліку: скриптові (перелік містить лише опубліковані), новіші першими. */
export function exportableVersions(methodology: MethodologyDto): ListedVersion[] {
  return [...scriptVersions(methodology.versions)].sort((a, b) => b.id - a.id);
}

/** Версія, яку експорт пропонує сам: чинна сьогодні, інакше найновіша. */
export function defaultExportVersion(methodology: MethodologyDto, today: string = todayIso()): ListedVersion | undefined {
  return currentScriptVersion(methodology.versions, today) ?? exportableVersions(methodology)[0];
}

/** Чи можна позначити методологію звіту до імпорту. */
export function isImportable(item: MethodologyImportItem): boolean {
  return item.action === 'createMethodology' || item.action === 'addVersion';
}

/** Запасне ім'я файлу, коли сервер його не назвав. */
export function fallbackExportName(now: Date = new Date()): string {
  const pad = (value: number): string => String(value).padStart(2, '0');

  return `methodologies-${String(now.getFullYear())}${pad(now.getMonth() + 1)}${pad(now.getDate())}.ecr-methodology.json`;
}

/**
 * Текст рядка звіту. Код — стабільний ключ сервера; невідомий код (новіший сервер) показує запасний текст сервера.
 *
 * ⚠ Ключі названо ЛІТЕРАЛАМИ, а не складено з коду: так сторож каталогу бачить кожен із них.
 */
export function issueText(issue: MethodologyPackageIssue): string {
  const p = issue.params;
  switch (issue.code) {
    case 'duplicateMethodology':
      return t('methodologyPackage.issue.duplicateMethodology', p);
    case 'invalidCode':
      return t('methodologyPackage.issue.invalidCode', p);
    case 'contentMissing':
      return t('methodologyPackage.issue.contentMissing');
    case 'invalidValue':
      return t('methodologyPackage.issue.invalidValue', p);
    case 'invalidVersion':
      return t('methodologyPackage.issue.invalidVersion', p);
    case 'nameTooLong':
      return t('methodologyPackage.issue.nameTooLong', p);
    case 'groupTooLong':
      return t('methodologyPackage.issue.groupTooLong', p);
    case 'nameInvalidCharacters':
      return t('methodologyPackage.issue.nameInvalidCharacters');
    case 'groupInvalidCharacters':
      return t('methodologyPackage.issue.groupInvalidCharacters');
    case 'scriptEmpty':
      return t('methodologyPackage.issue.scriptEmpty');
    case 'scriptTooLarge':
      return t('methodologyPackage.issue.scriptTooLarge', p);
    case 'scriptHashMismatch':
      return t('methodologyPackage.issue.scriptHashMismatch');
    case 'tooManyTests':
      return t('methodologyPackage.issue.tooManyTests', p);
    case 'testInvalid':
      return t('methodologyPackage.issue.testInvalid', p);
    case 'kindDiffers':
      return t('methodologyPackage.issue.kindDiffers', p);
    case 'versionNumberUnavailable':
      return t('methodologyPackage.issue.versionNumberUnavailable', p);
    case 'versionRenumbered':
      return t('methodologyPackage.issue.versionRenumbered', p);
    case 'methodologyInactive':
      return t('methodologyPackage.issue.methodologyInactive');
    case 'sourceNotPublished':
      return t('methodologyPackage.issue.sourceNotPublished', p);
    case 'rulesNotTransferred':
      return t('methodologyPackage.issue.rulesNotTransferred', p);
    case 'requiredInputsNotTransferred':
      return t('methodologyPackage.issue.requiredInputsNotTransferred', p);
    case 'rowActivityFilterNotTransferred':
      return t('methodologyPackage.issue.rowActivityFilterNotTransferred', p);
    case 'libraryInPackage':
      return t('methodologyPackage.issue.libraryInPackage', p);
    case 'libraryMissing':
      return t('methodologyPackage.issue.libraryMissing', p);
    case 'scriptDiagnostics':
      return t('methodologyPackage.issue.scriptDiagnostics', p);
    case 'libraryNotIncluded':
      return t('methodologyPackage.issue.libraryNotIncluded', p);
    case 'testSkipped':
      return t('methodologyPackage.issue.testSkipped', p);
    default:
      return issue.detail;
  }
}

/** Напис дії плану. */
export function actionText(action: string): string {
  switch (action) {
    case 'createMethodology':
      return t('methodologyPackage.action.createMethodology');
    case 'addVersion':
      return t('methodologyPackage.action.addVersion');
    case 'unchanged':
      return t('methodologyPackage.action.unchanged');
    default:
      return t('methodologyPackage.action.blocked');
  }
}

/** Зведення вивантаженого файлу: число методологій і зауваги експорту (напр. бібліотека, якої пакет не несе). */
export async function summarizeExport(
  blob: Blob,
): Promise<{ readonly count: number; readonly warnings: readonly MethodologyPackageIssue[] }> {
  try {
    const value = JSON.parse(await blob.text()) as { methodologies?: unknown; warnings?: unknown };

    return {
      count: Array.isArray(value.methodologies) ? value.methodologies.length : 0,
      warnings: Array.isArray(value.warnings) ? (value.warnings as MethodologyPackageIssue[]) : [],
    };
  } catch {
    return { count: 0, warnings: [] }; // ⚠ Файл уже збережено; зведення — зручність.
  }
}
