import { language, t } from '@/shared/i18n';
import { EcrApiError } from '@/api/client';
import { textOf } from '../typeEditor/labels';
import type {
  CreatePermitGroupRequest,
  PermitGroupDto,
  ReplacePermitGroupTypesRequest,
  UpdatePermitGroupRequest,
} from './groupsApi';

/**
 * Pure model of the «Groups» screen (permit type groups): list rows, indicators, search, drawer form draft,
 * a mirror of server checks and parsing of server refusals into fields. Nothing from React and network.
 */

/** Value of `?panel=` for the create drawer (a group code starts with a letter, so a clash with `_` is impossible). */
export const NewGroupPanel = '_new';

/** Valid group code (a mirror of the server rule): a letter, then letters/digits/`_`, up to 59 characters. */
export const GroupCodePattern = /^[A-Za-z][A-Za-z0-9_]{0,58}$/;

/** Text length limits (per language), as in the group contract. */
export const GroupNameMax = 256;
export const GroupDescriptionMax = 1000;

/** Catalog languages in which the admin enters the name and description (decision `D-95`: en, ru, kz). */
export const GroupLanguages = ['en', 'ru', 'kz'] as const;

export function isValidGroupCode(code: string): boolean {
  return GroupCodePattern.test(code);
}

/** Group name in the user's language (fallback languages - as `textOf`); an empty one is replaced by the code. */
export function groupName(group: Pick<PermitGroupDto, 'code' | 'nameL10n'>, lang: string = language()): string {
  const name = textOf(group.nameL10n, lang);

  return name === '' ? group.code : name;
}

/** Group description in the user's language; empty if there is none. */
export function groupDescription(group: Pick<PermitGroupDto, 'descriptionL10n'>, lang: string = language()): string {
  return textOf(group.descriptionL10n, lang);
}

/** «Water supply · Wastewater»: names of the composition types in display order. */
export function typesText(group: Pick<PermitGroupDto, 'types'>, lang: string = language()): string {
  return group.types.map((type) => textOf(type.nameL10n, lang) || type.code).join(' · ');
}

/** Strip indicators above the list. */
export interface GroupsStats {
  readonly all: number;
  readonly active: number;
  readonly inactive: number;
}

export function groupsStats(groups: readonly PermitGroupDto[]): GroupsStats {
  const active = groups.filter((group) => group.isActive).length;

  return { all: groups.length, active, inactive: groups.length - active };
}

/** Indicator that filters the list (`?stat=`); an unknown value filters nothing out. */
export type GroupsStat = 'active' | 'inactive';

export function groupsStatParam(value: string | null): GroupsStat | '' {
  return value === 'active' || value === 'inactive' ? value : '';
}

/** Search by code, name and description in any language and by the name of the composition types; case does not matter. */
export function matchesNeedle(group: PermitGroupDto, needle: string): boolean {
  const query = needle.trim().toLocaleLowerCase();
  if (query === '') return true;

  const haystack = [
    group.code,
    ...Object.values(group.nameL10n),
    ...Object.values(group.descriptionL10n),
    ...group.types.flatMap((type) => [type.code, ...Object.values(type.nameL10n)]),
  ]
    .join(' ')
    .toLocaleLowerCase();

  return haystack.includes(query);
}

export function filterGroups(groups: readonly PermitGroupDto[], filter: { needle: string; stat: GroupsStat | '' }): PermitGroupDto[] {
  return groups.filter(
    (group) =>
      matchesNeedle(group, filter.needle) &&
      (filter.stat === '' || (filter.stat === 'active' ? group.isActive : !group.isActive)),
  );
}

/** Whether the group is used by templates: then it is only deactivated (the server rejects deletion with `ECR-PRM-4098`). */
export function isGroupUsed(group: Pick<PermitGroupDto, 'usedInColumns' | 'usedInTemplates'>): boolean {
  return group.usedInColumns > 0 || group.usedInTemplates > 0;
}

/** «3 templates · 5 columns» or «Not used». */
export function usageText(group: Pick<PermitGroupDto, 'usedInColumns' | 'usedInTemplates'>): string {
  return isGroupUsed(group)
    ? t('permits.groups.used', { templates: String(group.usedInTemplates), columns: String(group.usedInColumns) })
    : t('permits.groups.usedNone');
}

/** Drawer form draft. */
export interface GroupDraft {
  readonly code: string;
  readonly name: Record<string, string>;
  readonly description: Record<string, string>;
  readonly isActive: boolean;
  /** Composition type codes in display order. */
  readonly typeCodes: readonly string[];
}

export function emptyDraft(): GroupDraft {
  return { code: '', name: {}, description: {}, isActive: true, typeCodes: [] };
}

export function draftOf(group: PermitGroupDto): GroupDraft {
  return {
    code: group.code,
    name: { ...group.nameL10n },
    description: { ...group.descriptionL10n },
    isActive: group.isActive,
    typeCodes: group.types.map((type) => type.code),
  };
}

/** Languages without text do not go into the request (an empty language is not «named empty»). */
export function compact(map: Readonly<Record<string, string>>): Record<string, string> {
  return Object.fromEntries(Object.entries(map).filter(([, value]) => value.trim() !== '')) as Record<string, string>;
}

/** What is wrong with the draft BEFORE sending; the key is the form field. An empty object - can be sent. */
export type DraftProblems = Partial<Record<'code' | 'name' | 'description', string>>;

/**
 * A mirror of server checks (`permitGroupCodeInvalid`, `permitGroupNameRequired`, `permitGroupTextTooLong`): the person
 * sees the reason next to the field, not a refusal after sending. The texts are the same keys as in the server response.
 * ⚠ The code is checked only on create: an existing one does not change.
 */
export function draftProblems(draft: GroupDraft, isNew: boolean): DraftProblems {
  const problems: { -readonly [K in keyof DraftProblems]: string } = {};

  if (isNew && !isValidGroupCode(draft.code)) problems.code = t('err.ECR-PRM-0422.permitGroupCodeInvalid', { code: draft.code });
  if (Object.values(draft.name).every((value) => value.trim() === '')) {
    problems.name = t('err.ECR-PRM-0422.permitGroupNameRequired');
  } else if (Object.values(draft.name).some((value) => value.length > GroupNameMax)) {
    problems.name = t('err.ECR-PRM-0422.permitGroupTextTooLong', { item: t('permits.groups.field.name'), max: String(GroupNameMax) });
  }
  if (Object.values(draft.description).some((value) => value.length > GroupDescriptionMax)) {
    problems.description = t('err.ECR-PRM-0422.permitGroupTextTooLong', {
      item: t('permits.groups.field.description'),
      max: String(GroupDescriptionMax),
    });
  }

  return problems;
}

/** Whether the name, description or activity changed (`PUT permit-groups/{code}` is needed). */
export function metaChanged(draft: GroupDraft, original: GroupDraft): boolean {
  return (
    draft.isActive !== original.isActive ||
    JSON.stringify(compact(draft.name)) !== JSON.stringify(compact(original.name)) ||
    JSON.stringify(compact(draft.description)) !== JSON.stringify(compact(original.description))
  );
}

/** Whether the composition changed (`PUT permit-groups/{code}/types` is needed); order is a change too. */
export function typesChanged(draft: GroupDraft, original: GroupDraft): boolean {
  return draft.typeCodes.join('\n') !== original.typeCodes.join('\n');
}

export function createBody(draft: GroupDraft): CreatePermitGroupRequest {
  const description = compact(draft.description);

  return {
    code: draft.code.trim(),
    nameL10n: compact(draft.name),
    descriptionL10n: Object.keys(description).length === 0 ? null : description,
    typeCodes: draft.typeCodes.length === 0 ? null : [...draft.typeCodes],
  };
}

export function updateBody(draft: GroupDraft, rowVersion: string): UpdatePermitGroupRequest {
  const description = compact(draft.description);

  return {
    nameL10n: compact(draft.name),
    descriptionL10n: Object.keys(description).length === 0 ? null : description,
    isActive: draft.isActive,
    rowVersion,
  };
}

export function typesBody(draft: GroupDraft, rowVersion: string): ReplacePermitGroupTypesRequest {
  return { typeCodes: [...draft.typeCodes], rowVersion };
}

/** Group refusal codes the screen distinguishes. */
export const GroupErrorCodes = {
  notFound: 'ECR-PRM-0405',
  duplicate: 'ECR-PRM-4097',
  inUse: 'ECR-PRM-4098',
  conflict: 'ECR-PRM-4099',
  invalid: 'ECR-PRM-0422',
} as const;

/** Form field a server refusal is bound to. */
export type GroupField = 'code' | 'name' | 'types';

/**
 * Which form field corresponds to the `messageKey` of the `0422`/`4097` refusal (otherwise - a refusal of the whole form, for example
 * `permitGroupTextTooLong`: the server does not say whether it is the name or the description).
 */
export function fieldOfMessageKey(messageKey: string): GroupField | null {
  switch (messageKey) {
    case 'err.ECR-PRM-0422.permitGroupCodeInvalid':
    case 'err.ECR-PRM-4097.code':
    case 'err.ECR-PRM-4097.registryCode':
      return 'code';
    case 'err.ECR-PRM-0422.permitGroupNameRequired':
      return 'name';
    case 'err.ECR-PRM-0422.permitGroupMemberDuplicate':
    case 'err.ECR-PRM-0422.permitGroupMemberUnknown':
    case 'err.ECR-PRM-0422.permitGroupMemberNotPublished':
      return 'types';
    default:
      return null;
  }
}

/** `messageKey` of the refusal and substitutions (`extensions2`) - as `problemText` sees them. */
export function messageKeyOf(error: unknown): { key: string; params: Record<string, string> } | null {
  if (!(error instanceof EcrApiError)) return null;
  const raw = error.problem.extensions2?.['messageKey'];
  if (typeof raw !== 'string' || raw === '') return null;

  const params: Record<string, string> = {};
  // `errorCode`/`correlationId` lie in the body next to the substitutions (extensions are flat), but are not needed in the text.
  const technical = new Set(['messageKey', 'errorCode', 'correlationId']);
  for (const [name, value] of Object.entries(error.problem.extensions2 ?? {})) {
    if (!technical.has(name) && (typeof value === 'string' || typeof value === 'number')) params[name] = String(value);
  }

  return { key: raw, params };
}
