import type { components } from '@/api/schema';
import { t } from '@/shared/i18n';
import type { TemplateImportReport, TemplateImportRequest } from './templatePackageApi';

/** A dependency of the import plan report (a registry, a permit type or group). */
export type ImportDependency = components['schemas']['TemplateImportDependencyDto'];

/** A plan remark. */
export type ImportIssue = components['schemas']['TemplateImportIssueDto'];

/** Dependency consents in the request. */
export type ImportAccept = components['schemas']['TemplateImportAcceptDto'];

/** The package in the request body. */
export type ImportPackage = TemplateImportRequest['package'];

/** The client file size limit — the same as the body ceiling on the server (32 MB; D-588, was 8 MB). */
export const MaxPackageBytes = 32 * 1024 * 1024;

/** The package format name (the `format` field). */
export const PackageFormat = 'ecr-template-package';

/** The dependency kind. */
export type DependencyKind = 'registry' | 'permitType' | 'permitGroup';

/** The action that needs consent: create the missing or add the missing to the existing. */
export type DependencyAction = 'create' | 'extend';

/** A dependency the person gives (or does not give) consent to. The key is `kind:CODE`, stable between repeated plans. */
export interface DependencyChoice {
  readonly key: string;
  readonly kind: DependencyKind;
  readonly code: string;
  readonly action: DependencyAction;
  readonly dependency: ImportDependency;
}

/** The file parse result: a package or the refusal reason (a label key). */
export type ParsedPackage =
  | { readonly ok: true; readonly package: ImportPackage }
  | { readonly ok: false; readonly reason: 'tooLarge' | 'notJson' | 'notPackage' };

/**
 * Parsing the package file on the client. The content is sent nowhere: only this function reads it, and then — only the import request.
 *
 * ⚠ Only "looks like a package" is checked: the real format, version and bounds check is done by the server (`422`).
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

/** The label of the file parse refusal reason. Keys are literals (the catalog guard). */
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

  // ⚠ "differs" without `additions` — only differences of the existing: nothing to add, we do not ask for consent.
  if (dependency.status === 'differs' && dependency.additions !== null && dependency.additions.total > 0) {
    return { key: `${kind}:${dependency.code}`, kind, code: dependency.code, action: 'extend', dependency };
  }

  return null;
}

/** Dependencies that have their own consent flag (the registries owned by permit types and groups do not). */
export function choicesOf(report: TemplateImportReport): readonly DependencyChoice[] {
  return [
    ...report.registries.map((d) => choiceOf('registry', d)),
    ...report.permitTypes.map((d) => choiceOf('permitType', d)),
    ...report.permitGroups.map((d) => choiceOf('permitGroup', d)),
  ].filter((choice): choice is DependencyChoice => choice !== null);
}

/**
 * Request consents from the checked flags.
 *
 * ⚠ Permit groups — under the permit TYPE lists: the request format has no separate lists for them (the server contract).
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

/** The canonical consent key: a change of the choice invalidates a report obtained for another. */
export function acceptKey(accept: ImportAccept): string {
  const sorted = (list: readonly string[] | null): string => [...(list ?? [])].sort().join(',');

  return [
    sorted(accept.createRegistries),
    sorted(accept.extendRegistries),
    sorted(accept.createPermitTypes),
    sorted(accept.extendPermitTypes),
  ].join('|');
}

/** What the template needs but is not checked. */
export interface UnmetRequirement {
  readonly choice: DependencyChoice;
  /** Where exactly the template needs the dependency (columns, rules). */
  readonly requiredBy: readonly string[];
  /** What exactly is missing in the existing dependency (empty — there is no dependency at all). */
  readonly requiredAdditions: readonly string[];
}

/** Dependencies without which the template does not work and there is no consent: the server will refuse anyway (`dependencyNotAccepted`). */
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

/** The reason "Import" is disabled. */
export type ImportBlockReason =
  | { readonly kind: 'checking' }
  | { readonly kind: 'unmet'; readonly unmet: readonly UnmetRequirement[] }
  | { readonly kind: 'blockers'; readonly count: number }
  | { readonly kind: 'unchanged' }
  | { readonly kind: 'missingPermissions'; readonly permissions: readonly string[] };

/**
 * Whether "Import" can be pressed and what prevents it.
 *
 * ⛔ The report must concern the CURRENT choice (`reportKey === currentKey`): the person must confirm what they saw.
 * The rights here are only a hint (the server checks itself).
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

  // ⚠ A shortage of consents is shown by `unmet` (with columns); server blockers without it — separately, so as not to duplicate the reason.
  const otherBlockers = report.blockers.filter((b) => b.kind !== 'dependencyNotAccepted');
  if (otherBlockers.length > 0 || (unmet.length === 0 && report.blockers.length > 0)) {
    reasons.push({ kind: 'blockers', count: unmet.length === 0 ? report.blockers.length : otherBlockers.length });
  }

  const missing = report.missingPermissions ?? [];
  if (missing.length > 0) reasons.push({ kind: 'missingPermissions', permissions: missing });

  return reasons;
}

/** The owner of a nested registry: `permitType CODE` → key `permitType:CODE`. */
export function ownerKey(ownedBy: string): string {
  const [kind, ...rest] = ownedBy.split(' ');

  return `${kind ?? ''}:${rest.join(' ')}`;
}

/** Registries that belong to permit types and groups — by the owner key. */
export function ownedRegistries(report: TemplateImportReport): ReadonlyMap<string, readonly ImportDependency[]> {
  const map = new Map<string, ImportDependency[]>();
  for (const registry of report.registries) {
    if (registry.ownedBy === undefined || registry.ownedBy === null) continue;
    const key = ownerKey(registry.ownedBy);
    map.set(key, [...(map.get(key) ?? []), registry]);
  }

  return map;
}

/** The reason for a dependency incompatibility (a catalog key and parameters from the server). */
export type ImportReason = components['schemas']['TemplateImportReasonDto'];

/** The place label (`header`, `table:T`, `list:T.F`, `group`) — from the catalog. Keys are literals. */
function whereText(token: string): string {
  if (token === 'header') return t('templatePackage.where.header');
  if (token === 'group') return t('templatePackage.where.group');
  if (token.startsWith('table:')) return t('templatePackage.where.table', { code: token.slice('table:'.length) });
  if (token.startsWith('list:')) return t('templatePackage.where.list', { code: token.slice('list:'.length) });

  return token;
}

/** The dependency kind label (`registry`, `permitType`, `permitGroup`). Keys are literals. */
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

/** The "inactive" flag in the differences list (`… (inactive)`) — a localized word. */
function itemsText(items: string): string {
  return items.split(', ').map((item) => (item.endsWith(' (inactive)') ? `${item.slice(0, -' (inactive)'.length)} ${t('templatePackage.itemInactive')}` : item)).join(', ');
}

/**
 * Text parameters from the server: data (codes, counters) stay as is; service tokens (`kind`, `where`, `items`) — words
 * from the catalog, so that in ru/kz no word stays English or Ukrainian.
 */
export function localizedParams(params: Readonly<Record<string, string>> | null | undefined): Record<string, string> {
  const result: Record<string, string> = {};
  for (const [key, value] of Object.entries(params ?? {})) {
    result[key] = key === 'kind' ? kindNounText(value) : key === 'where' ? whereText(value) : key === 'items' ? itemsText(value) : value;
  }

  return result;
}

/**
 * The remark text (a blocker, a warning, a publication remark) from the catalog by the server's `messageKey` and `params`.
 *
 * ⚠ Without a key (old server) the fallback `detail` stays — not localized, but nothing is lost.
 */
export function issueText(issue: ImportIssue): string {
  const key = issue.messageKey;
  if (key === undefined || key === null || key.length === 0) return issue.detail;

  return t(key, localizedParams(issue.params));
}

/** The incompatibility reason text from the catalog by the server's key and parameters. */
export function reasonText(reason: ImportReason): string {
  return t(reason.messageKey, localizedParams(reason.params));
}

/** The text of a validator of another subsystem (the manual permit type path) that the reason carries in the `message` parameter; otherwise `null`. */
export function foreignMessageOf(reason: ImportReason): string | null {
  const message = reason.params['message'];

  return message === undefined || message.length === 0 ? null : message;
}

/** The dependency status label. Keys are literals. */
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

/** The default export file name if the server did not name it. */
export function fallbackExportName(templateCode: string, version: string): string {
  return `${templateCode}-${version}.ecr-template.json`;
}
