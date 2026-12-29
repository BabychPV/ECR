import { EcrApiError } from '@/api/client';
import type { components } from '@/api/schema';
import type { TreeLevel, TreeNode } from '@/shared/ui/TreeEditor';

// ✎ no-hardcode-templates PR9b: code of the NAE structure registry — from the server by the role `nae.tree` (`useSystemRegistryCodes`).

export type NodeDetail = components['schemas']['RegistryEntryDetailDto'];
export type NodeUpsertBody = components['schemas']['RegistryEntryUpsertDto'];
type RegistryField = components['schemas']['RegistryFieldDto'];

/** Where the form leads: a new node under a parent at a level, or editing an existing one. */
export type NodeFormTarget =
  | { readonly mode: 'create'; readonly parent: TreeNode | null; readonly level: TreeLevel }
  | { readonly mode: 'edit'; readonly node: TreeNode };

/** Form values: code, name in catalog languages, registry attributes as text (the server knows the types and will reject the excess). */
export interface NodeFormState {
  readonly code: string;
  readonly display: Readonly<Record<string, string>>;
  readonly values: Readonly<Record<string, string>>;
}

export const EmptyNodeForm: NodeFormState = { code: '', display: {}, values: {} };

/** NAE business key fields (`NaeTreeSchema`): the NAE number; region and area are derived by the server from ancestors. */
export const NaeCodeField = 'NaeCode';
export const NaeRegionField = 'RegionCode';
export const NaeAreaField = 'AreaCode';

/** AF path: the server stores it for the AF sync, but it is not in the node card (human 04.11: «why show Path AF»). */
export const NaeAfPathField = 'AfPath';

/** The language whose name is required on every NAE tree node (Q1, 03.11); `ru` and `kz` - optional. */
export const RequiredNameLanguage = 'en';

/** Level code of the node the form is open for: new - the chosen one, existing - its own (`null` - no level). */
export function targetLevelCode(target: NodeFormTarget): string | null {
  return target.mode === 'create' ? target.level.code : (target.node.levelCode ?? null);
}

/**
 * Fields of the node's type (level): its own and the fields of all levels (`levelCode == null`). A node without a level sees only the fields of all levels.
 * ⛔ The filter is needed and the server knows it: a non-empty value of another level's field - `422 fieldLevelMismatch`.
 */
export function fieldsForLevel(fields: readonly RegistryField[], levelCode: string | null): RegistryField[] {
  return fields.filter(
    (field) => field.code !== NaeAfPathField && (field.levelCode === undefined || field.levelCode === null || field.levelCode === levelCode),
  );
}

/**
 * The field is driven by the server (region and area - from ancestors, AF path - from loading): the form only shows it.
 * ⚠ Exception: `RegionCode` is written on a REGION node, `AreaCode` - on an AREA node (this is their code); on other levels both
 * are derived from ancestors and stay read-only, whatever the field flag says.
 */
export function isServerField(
  field: Pick<RegistryField, 'isReadOnly' | 'isRetired'> & { readonly code?: string },
  levelCode: string | null = null,
): boolean {
  // A retired field takes no input on any level.
  if (field.isRetired === true) return true;
  if (field.code === NaeRegionField) return levelCode !== 'REGION';
  if (field.code === NaeAreaField) return levelCode !== 'AREA';

  return field.isReadOnly === true;
}

/** NAE source level: only on it the server stores the derived region and area. */
export const NaeSourceLevel = 'SRC';

/**
 * A server field is shown in the card of this level. Derived region and area are stored by the server only on sources (SRC): on
 * SITE/EQUIP (and the area on REGION, the region on AREA) there is always «—», which read as a failure (AN-161), so there is no row.
 */
export function showsServerField(field: { readonly code?: string }, levelCode: string | null): boolean {
  if (field.code === NaeRegionField || field.code === NaeAreaField) return levelCode === NaeSourceLevel;

  return true;
}

/** Form state from a full record. `null` from the server - the field is not filled, in the form it is an empty string. */
export function formOfDetail(detail: NodeDetail): NodeFormState {
  const values: Record<string, string> = {};
  for (const [field, value] of Object.entries(detail.values)) values[field] = value === null || value === undefined ? '' : String(value);

  return { code: detail.code, display: { ...(detail.displayL10n.values ?? {}) }, values };
}

/** Field errors visible BEFORE the request. An empty object - can be saved. */
export interface NodeFormProblems {
  readonly code?: 'required';
  readonly display?: 'required';
  readonly values: Readonly<Record<string, 'required'>>;
}

/**
 * Client check: code, English name and the required fields of its type.
 *
 * ⚠ `fields` - only the fields the person enters (of its level, without server fields). The rest (NAE number uniqueness, level
 * order, value types) is known only to the server: its refusal is shown next to the field (`serverFieldProblem`) or as a notification.
 */
export function validateNode(
  fields: readonly Pick<RegistryField, 'code' | 'isRequired'>[],
  form: NodeFormState,
  codeAutomatic = false,
): NodeFormProblems {
  const values: Record<string, 'required'> = {};
  for (const field of fields) {
    if (field.isRequired && (form.values[field.code] ?? '').trim().length === 0) values[field.code] = 'required';
  }

  const named = (form.display[RequiredNameLanguage] ?? '').trim().length > 0;

  return {
    ...(!codeAutomatic && form.code.trim().length === 0 ? { code: 'required' as const } : {}),
    ...(named ? {} : { display: 'required' as const }),
    values,
  };
}

export function hasProblems(problems: NodeFormProblems): boolean {
  return problems.code !== undefined || problems.display !== undefined || Object.keys(problems.values).length > 0;
}

/**
 * Body of `POST …/entries` for a node.
 *
 * ⛔ Create: `id: null`, parent and level - from the place where the person clicked «Add child»; the server requires a level for
 * a new record of a hierarchical registry. Edit: `levelCode: null` (the level stays; changing it is «Move to…»),
 * the parent - the one it was (editing attributes does not move the node).
 *
 * ⚠ The name carries all form languages, and a language the person erased - as an empty string (the server merges the name with the existing one:
 * an absent one stays, an empty one is removed). Values - only of the fields the person enters (`fields`: of its level, without
 * server fields), and only changed ones; an erased field - `null`.
 */
export function buildNodeBody(input: {
  readonly registryId: number;
  readonly fields: readonly Pick<RegistryField, 'code'>[];
  readonly target: NodeFormTarget;
  readonly parentEntryId: number | null;
  readonly initial: NodeFormState;
  readonly current: NodeFormState;
  /** The code is issued by the system: for a new node it goes empty (the server will refuse if it is named). */
  readonly codeAutomatic?: boolean;
  /** Edit: the version `initial` was read with; the server refuses the save when the record has another one (D01). */
  readonly version?: string | null;
}): NodeUpsertBody {
  const { target, initial, current } = input;
  const display: Record<string, string> = { ...current.display };
  for (const language of Object.keys(initial.display)) {
    if (!(language in current.display)) display[language] = '';
  }

  const values: Record<string, string | null> = {};
  for (const field of input.fields) {
    // A new node carries all non-empty values, an edit - only changed ones.
    const before = target.mode === 'create' ? '' : (initial.values[field.code] ?? '');
    const after = current.values[field.code] ?? '';
    if (after !== before) values[field.code] = after.trim().length === 0 ? null : after;
  }

  return {
    id: target.mode === 'edit' ? Number(target.node.id) : null,
    registryDefId: input.registryId,
    code: input.codeAutomatic === true && target.mode === 'create' ? '' : current.code.trim(),
    display: { values: display },
    parentEntryId: input.parentEntryId,
    levelCode: target.mode === 'create' ? target.level.code : null,
    values,
    ...(target.mode === 'edit' ? { baseVersion: input.version ?? null } : {}),
  };
}

/** Server refusals that belong to a specific form field. */
export type ServerFieldProblem = 'codeTaken' | 'codeAutomatic' | 'keyTaken' | 'naeCodeTaken' | 'nameEnRequired';

const CodeTakenKey = 'err.ECR-REG-0409.entryCodeTaken';
const CodeAutomaticKey = 'err.ECR-REG-0422.entryCodeAutomatic';
/** The business key (NAE code + region + area) is already taken by someone. */
const KeyTakenKeys: readonly string[] = ['err.ECR-REG-4092.keyTaken', 'err.ECR-REG-4092.keyWindowOverlap'];
/** The NAE number is taken in its region and on the chosen On/Offshore (Q3, 03.11). */
const NaeCodeTakenKey = 'err.ECR-REG-4094.naeCodeTaken';
const NameEnRequiredKey = 'err.ECR-REG-0422.naeNameEnRequired';

/** Catalog key of the server refusal (`extensions2.messageKey`), if there is one. */
export function serverMessageKey(error: unknown): string | null {
  if (!(error instanceof EcrApiError)) return null;
  const key = error.problem.extensions2?.['messageKey'];

  return typeof key === 'string' ? key : null;
}

/**
 * Code of the record that already holds the business key (`entryCode` in the body of the `ECR-REG-4092` refusal), if the server named it.
 * ⚠ This is the record's technical code: the person needs it only as «here is who holds the key».
 */
export function serverKeyHolder(error: unknown): string | null {
  if (!(error instanceof EcrApiError)) return null;
  const holder = error.problem.extensions2?.['entryCode'];

  return typeof holder === 'string' && holder !== '' ? holder : null;
}

/** Who holds the NAE number (`409 ECR-REG-4094`): the number in normalized form, the scope and the holding record. */
export interface NaeCodeHolder {
  readonly naeCode: string;
  readonly region: string;
  readonly area: string;
  readonly entryCode: string;
  /** The holding record the link leads to; `null` - the server did not name it. */
  readonly entryId: number | null;
}

export function serverNaeCodeHolder(error: unknown): NaeCodeHolder | null {
  if (!(error instanceof EcrApiError) || serverMessageKey(error) !== NaeCodeTakenKey) return null;
  const read = (key: string): string => {
    const value = error.problem.extensions2?.[key];

    return typeof value === 'string' || typeof value === 'number' ? String(value) : '';
  };
  const id = Number(read('entryId'));

  return {
    naeCode: read('naeCode'),
    region: read('regionCode'),
    area: read('areaCode'),
    entryCode: read('entryCode'),
    entryId: Number.isInteger(id) && id > 0 ? id : null,
  };
}

/**
 * Whether the refusal is about a form field: «code is taken» (409), «code is automatic» (422), «NAE number is taken» (409), «English name
 * is required» (422). The other refusals (level order, right, failure) - a notification, the field is not highlighted.
 */
export function serverFieldProblem(error: unknown): ServerFieldProblem | null {
  const key = serverMessageKey(error);
  if (key === CodeTakenKey) return 'codeTaken';
  if (key === CodeAutomaticKey) return 'codeAutomatic';
  if (key === NaeCodeTakenKey) return 'naeCodeTaken';
  if (key === NameEnRequiredKey) return 'nameEnRequired';
  if (key !== null && KeyTakenKeys.includes(key)) return 'keyTaken';

  return null;
}
