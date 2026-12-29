import type {
  RegistryDefinitionDto,
  RegistryFieldSaveDto,
  RegistryRuleDto,
  RegistryRuleSaveDto,
  SaveRegistryDefinitionDto,
} from '@/api/types';
import { normalizeDecimal } from '@/shared/format/decimal';
import { expandExponentInput } from '@/shared/format/number';
import { normalizeUserDecimal } from '@/shared/format/userDecimal';
import { compositionSave, type CompositionDraft } from './rc816/composition';

/**
 * Field types the person chooses in the "add field" form — by the example of
 * `templates/column.ts` `EditableDataTypes` and for the same reason.
 *
 * ⛔ `Formula`/`Calculated` are deliberately absent: they are computed by the methodology engine
 * (`ColumnDef.IsComputed` / `cfg.CalculationBinding`), not by a person by hand.
 * A registry field created through THIS form always stores the entered
 * value — choosing one of these two kinds would give a field that promises
 * a calculation nobody actually performs.
 */
export const EditableFieldDataTypes = [
  'String',
  'Int',
  'Decimal',
  'Bool',
  'Date',
  'Lookup',
  'Unit',
] as const;

/** What a saved draft has in the languages the screen is not shown in. */
export type OtherLanguages = Readonly<Record<string, string>>;

/** The texts in the languages other than the one of the screen; `undefined` - there are none. */
export function otherLanguages(values: OtherLanguages | null | undefined, language: string): OtherLanguages | undefined {
  const others = Object.entries(values ?? {}).filter(([key, value]) => key !== language && value.trim() !== '');
  return others.length === 0 ? undefined : Object.fromEntries(others);
}

/** Value type of a new registry field. */
export type FieldDataType = (typeof EditableFieldDataTypes)[number];

/**
 * Types for which a unit of measure makes sense (`RegistryFieldDto.unitId`).
 *
 * ⚠ Not `Unit` itself: a field of type `Unit` stores the CHOICE of a unit per row
 * (`ValueUnitId`, `R-A4`) — this is different from the label "in which units the
 * number is measured" for `Int`/`Decimal`.
 */
export const NumericFieldTypes: readonly FieldDataType[] = ['Int', 'Decimal'];

/**
 * Registry rule kinds — **exactly four** (directive №06 `H-10`).
 *
 * ⛔ A fifth — `ValidityWindow` — is deliberately absent here, although it stands fifth
 * in `reference/design/07-data-model.md`. The validity window of an entry is its
 * **fields** `validFrom`/`validTo` (`FR-8.5`), not a rule: a duplicate rule would give
 * two sources of truth about validity, and they would diverge silently — exactly on
 * the window boundary, where the cost of an error is highest.
 *
 * ⚠ The list here is not "form convenience". It must match the list on the
 * server (`RegistryRuleKind`), and that is why it is extracted into a module that
 * is covered by a test, not scattered over `<option>` inside the markup.
 */
export const RuleKinds = ['RequiredWhen', 'UniqueWithin', 'Expression', 'CrossRegistry'] as const;

/** Registry rule kind. */
type RuleKind = (typeof RuleKinds)[number];

/** Rule violation levels. */
export const Severities = ['Info', 'Warning', 'Error'] as const;

/**
 * A rule in the editing state.
 *
 * ⚠ `id === null` means "new"; the server tells create from edit by exactly
 * this field, and inventing an identifier on the client would mean sending an edit
 * of someone else's rule.
 */
export interface RuleDraft {
  readonly id: number | null;
  readonly code: string;
  readonly ruleKind: string;
  readonly expression: string;
  readonly severity: string;
  /** What the person who breaks the rule sees, in the language of the screen; the others are in `otherMessages`. */
  readonly message: string;
  readonly otherMessages?: OtherLanguages | undefined;
  readonly isActive: boolean;
  /**
   * Parameters of the rule as the server returned them, sent back with every save: without them the save would erase what the rule is about
   * (the field, the child registry, the allowed deviation). Those of a sum rule can be changed ({@link withSumParameters}).
   */
  readonly parametersJson?: string | null;
}

/**
 * Reduces a rule from the server to a form suitable for editing.
 *
 * @param rule The rule from the server response.
 * @param language The language whose label the form shows.
 */
export function toDraft(rule: RegistryRuleDto, language: string): RuleDraft {
  return {
    id: rule.id,
    code: rule.code,
    ruleKind: rule.ruleKind,
    expression: rule.expression,
    severity: rule.severity,
    message: rule.messageL10n.values?.[language] ?? '',
    otherMessages: otherLanguages(rule.messageL10n.values, language),
    isActive: rule.isActive,
    parametersJson: rule.parametersJson,
  };
}

/** What a "sum of children" rule is made from; numbers as text, or what the person has typed. */
export interface SumRuleParameters {
  readonly child: string;
  readonly field: string;
  readonly target: string;
  readonly tolerance: string;
  /** The sum below which the parts are probably incomplete; `''` - not named, the check that reads it has its own. */
  readonly incompleteBelow: string;
}

function parametersOf(rule: RuleDraft): Record<string, unknown> | null {
  try {
    const parsed: unknown = JSON.parse(rule.parametersJson ?? 'null');
    return parsed !== null && typeof parsed === 'object' && !Array.isArray(parsed) ? (parsed as Record<string, unknown>) : null;
  } catch {
    return null;
  }
}

/**
 * The parameters of a rule whose condition the server writes itself (`RegistryRuleCompiler.PrepareAsync`); `null` - the condition is typed by a
 * person. ⛔ The same test as on the server: a condition that is typed over there is replaced at the next save.
 */
export function sumRuleParameters(rule: RuleDraft): SumRuleParameters | null {
  const parameters = rule.ruleKind === 'Expression' ? parametersOf(rule) : null;
  if (parameters === null) return null;
  const text = (name: string): string => {
    const value = parameters[name];
    if (typeof value === 'number') return expandExponentInput(String(value));
    return typeof value === 'string' ? value : '';
  };
  if (text('template').trim() !== 'childSum') return null;

  return {
    child: text('child'),
    field: text('field'),
    target: text('target'),
    // Without the parameter the server allows no deviation.
    tolerance: 'tolerance' in parameters ? text('tolerance') : '0',
    incompleteBelow: text('incompleteBelow'),
  };
}

/** The open forms "Sum of the parts" by the place of the rule. The page keeps them: a tab that is left is unmounted. */
export type SumForms = Readonly<Record<number, SumRuleParameters>>;

/** The codes of the rules whose form is open (a rule without a code - its number in the list): their values are in no rule yet. */
export function openSums(forms: SumForms, rules: readonly RuleDraft[]): string[] {
  // A new rule may have become another kind meanwhile: its form is not shown, and must not block anything.
  return rules.flatMap((rule, index) =>
    forms[index] !== undefined && rule.ruleKind === 'Expression' ? [rule.code.trim() || String(index + 1)] : [],
  );
}

/** The condition the server writes for a "sum of children" rule (`RegistryRuleTemplates.ChildSumExpression`); only to recognise it, not to read it. */
const WrittenSum = /^ABS\(REGSUM\('[^']+', ROW\.\S+ = THIS, ROW\.\S+\) - .+\) <= .+ OR REGCOUNT\('[^']+', ROW\.\S+ = THIS\) = 0$/;

/** Whether the rule was made from parameters and has lost them: a save on this screen used to erase them. */
export function hasLostParameters(rule: RuleDraft): boolean {
  return rule.ruleKind === 'Expression' && sumRuleParameters(rule) === null && WrittenSum.test(rule.expression.trim());
}

/** A typed number as the server reads it (`12,5` - `12.5`); what is not a number stays as typed. */
export function serverText(typed: string): string {
  const read = normalizeUserDecimal(typed);
  return read.kind === 'number' ? read.text : typed;
}

/** The rule with other parameters; the server writes the condition from them. */
export function withSumParameters(rule: RuleDraft, { incompleteBelow, ...parameters }: SumRuleParameters): RuleDraft {
  return withIncompleteBelow({ ...rule, parametersJson: JSON.stringify({ ...parametersOf(rule), template: 'childSum', ...parameters }) }, incompleteBelow);
}

/** The rule with another limit of an incomplete sum; an empty text takes the limit out. */
export function withIncompleteBelow(rule: RuleDraft, typed: string): RuleDraft {
  const { incompleteBelow: _, ...others }: Record<string, unknown> = parametersOf(rule) ?? {};
  return { ...rule, parametersJson: JSON.stringify(typed.trim() === '' ? others : { ...others, incompleteBelow: serverText(typed) }) };
}

/** Whether the server takes the limit (`RegistryRuleTemplates.IncompleteBelow`): not named, or above zero and below the sum the rule asks for. */
export function isIncompleteBelow({ incompleteBelow, target }: SumRuleParameters): boolean {
  if (incompleteBelow.trim() === '') return true;
  const limit = normalizeDecimal(incompleteBelow);
  return limit !== null && Number(limit) > 0 && Number(limit) < Number(target);
}

/** The sum of which a check reads the limit of an incomplete sum, as the server says it; `null` - of none. */
export type IncompleteSum = NonNullable<RegistryDefinitionDto['incompleteSum']> | null;

/** Whether a check reads the limit of this rule: it adds up what the server names. The codes are compared as there, without regard to case. */
export function readsIncompleteBelow({ child, field, target }: SumRuleParameters, limitOf: IncompleteSum): boolean {
  const same = (one: string, other: string): boolean => one.trim().toUpperCase() === other.toUpperCase();
  return limitOf !== null && same(child, limitOf.child) && same(field, limitOf.field) && Number(target) === Number(limitOf.target);
}

/** The rule with another tolerance. As text, not a number: `0.0` on the way to `0.05` must not become `0`; the server reads both. */
export function withTolerance(rule: RuleDraft, typed: string): RuleDraft {
  return { ...rule, parametersJson: JSON.stringify({ ...parametersOf(rule), tolerance: serverText(typed) }) };
}

/** Whether the server reads the text as a number (`RegistryRuleTemplates.Number`): no comma and no exponent. */
export function isTarget(text: string): boolean {
  return normalizeDecimal(text) !== null;
}

/** The same, and not below zero: any other tolerance is refused at the save. */
export function isTolerance(text: string): boolean {
  return normalizeDecimal(text)?.startsWith('-') === false;
}

/** Whether the rule says anything, in any language. */
export function saysWhatIsWrong(draft: RuleDraft): boolean {
  return draft.message.trim() !== '' || draft.otherMessages !== undefined;
}

/**
 * Whether the rule may be saved with the message it has. A new one must say something: an empty message leaves the person in front of a refusal
 * that names nothing. Rules that were saved without one can be saved again; the form marks them ({@link saysWhatIsWrong}).
 */
export function hasRuleMessage(draft: RuleDraft): boolean {
  return draft.id !== null || saysWhatIsWrong(draft);
}

/** Whether the rule is ready to save: it can fire, and it says what is wrong. */
export function isComplete(draft: RuleDraft): boolean {
  return canFire(draft) && hasRuleMessage(draft);
}

/**
 * Whether the rule has everything it needs to fire.
 *
 * ⛔ An empty predicate is not "a rule without a condition" but a rule that will never
 * fire and will look configured. The server rejects it
 * (`ECR-REG-0422`); the check is needed here so that "save" cannot be pressed
 * and get a refusal of the whole set because of one row.
 *
 * @param draft The rule in the editing state.
 */
export function canFire(draft: RuleDraft): boolean {
  const sum = sumRuleParameters(draft);
  return (
    draft.code.trim().length > 0
    // The condition of a sum rule is written by the server, also the first one.
    && (sum === null ? draft.expression.trim().length > 0 : isTolerance(sum.tolerance) && isIncompleteBelow(sum))
    && (RuleKinds as readonly string[]).includes(draft.ruleKind)
    && (Severities as readonly string[]).includes(draft.severity)
  );
}

export type LinkEdits = Readonly<Record<number, number | null>>;

/** Level edits of existing fields: the level code; `''` - a field of all levels (`RegistryFieldSaveDto.levelCode`). */
export type LevelEdits = Readonly<Record<number, string>>;

/**
 * Level edits of existing fields that differ from the published description (restoring from a draft).
 * ⚠ `levelCode: null` in a draft is "no change", not an edit.
 */
export function draftLevelEdits(
  fields: readonly { readonly id: number | null; readonly levelCode?: string | null | undefined }[],
  definition: RegistryDefinitionDto,
): LevelEdits {
  const edits: Record<number, string> = {};
  for (const field of fields) {
    if (field.id === null || field.levelCode === undefined || field.levelCode === null) continue;
    const current = definition.fields.find((f) => f.id === field.id)?.levelCode ?? '';
    if (current !== field.levelCode) edits[field.id] = field.levelCode;
  }
  return edits;
}

/** Role edits of existing fields: the role; `''` - no role (`RegistryFieldSaveDto.systemRole`). */
export type RoleEdits = Readonly<Record<number, string>>;

/** Role edits of existing fields that differ from the published description (restoring from a draft); `null` is "no change". */
export function draftRoleEdits(
  fields: readonly { readonly id: number | null; readonly systemRole?: string | null | undefined }[],
  definition: RegistryDefinitionDto,
): RoleEdits {
  const edits: Record<number, string> = {};
  for (const field of fields) {
    if (field.id === null || field.systemRole === undefined || field.systemRole === null) continue;
    const current = definition.fields.find((f) => f.id === field.id)?.systemRole ?? '';
    if (current !== field.systemRole) edits[field.id] = field.systemRole;
  }
  return edits;
}

/**
 * Relation edits of existing fields that differ from the published description (restoring from a draft).
 *
 * @param fields Draft fields.
 * @param definition The published description.
 */
export function draftLinkEdits(
  fields: readonly { readonly id: number | null; readonly lookupRegistryDefId: number | null }[],
  definition: RegistryDefinitionDto,
): LinkEdits {
  const edits: Record<number, number | null> = {};
  for (const field of fields) {
    const current = definition.fields.find((f) => f.id === field.id);
    if (field.id !== null && current?.dataType === 'Lookup' && current.lookupRegistryDefId !== field.lookupRegistryDefId) {
      edits[field.id] = field.lookupRegistryDefId;
    }
  }
  return edits;
}

/**
 * The text typed on the screen together with what the draft already has in the other languages: the server stores the request as it comes, and
 * a language that is not sent is lost. An empty text is not sent when another language has one.
 */
function withOtherLanguages(text: string, language: string, others: OtherLanguages | undefined): { values: Record<string, string> } {
  return { values: text.trim() === '' && others !== undefined ? { ...others } : { ...others, [language]: text } };
}

/**
 * Builds the save-description request.
 *
 * ⛔ EXISTING fields go **unchanged** — the constructor shows them, not edits them.
 * Sending fewer fields than exist would ask the server to delete them, and
 * it refuses: `dic.RegistryValue` references the field by a foreign key, and
 * deleting the field would erase the values.
 *
 * ⚠ NEW fields (`newFields`) are a separate thing, not an "edit": the server tells them
 * from existing ones the same way as rules — by `id === null`
 * (`RegistryFieldSaveDto`, `SaveRegistryDefinitionHandler.ApplyFields`).
 * The order (`ordinal`) of new fields is assigned AFTER all existing ones — the form
 * does not let existing fields be reordered, so new ones are only appended to the end.
 *
 * @param definition The description received from the server.
 * @param rules Rules after the edit.
 * @param newFields New fields added in this session (not saved yet).
 * @param reason The reason for the change; the server requires it non-empty.
 * @param language The language in which the violation text and the new field name were entered.
 */
export function buildSaveRequest(
  definition: RegistryDefinitionDto,
  rules: readonly RuleDraft[],
  newFields: readonly FieldDraft[],
  reason: string,
  language: string,
  linkEdits: LinkEdits = {},
  levelEdits: LevelEdits = {},
  roleEdits: RoleEdits = {},
): SaveRegistryDefinitionDto {
  const existingFields: RegistryFieldSaveDto[] = definition.fields.map((field, index) => ({
    id: field.id,
    code: field.code,
    nameL10n: field.nameL10n,
    dataType: field.dataType,
    ordinal: index + 1,
    isRequired: field.isRequired,

    // ⚠ `isScopeField` is the key-ness: the server returns it under this name because
    // it is the key fields that `RoleAssignment.ScopeJson` takes. Sending `false`
    // here would mean asking to remove the registry's business key.
    isKey: field.isScopeField,
    // FR-8.12: the link target of an existing field — from the edit list of the "Relations" tab (`null` — remove).
    lookupRegistryDefId: field.id in linkEdits ? (linkEdits[field.id] ?? null) : field.lookupRegistryDefId,
    unitId: field.unitId,
    // Node types: an existing field's level changes only by an explicit edit; `null` - no change (an old client does not remove the binding).
    ...(field.id in levelEdits ? { levelCode: levelEdits[field.id] ?? null } : {}),
    ...(field.id in roleEdits ? { systemRole: roleEdits[field.id] ?? null } : {}),
  }));

  const addedFields: RegistryFieldSaveDto[] = newFields.map((draft, index) => ({
    id: null,
    code: draft.code.trim(),
    nameL10n: withOtherLanguages(draft.name.trim(), language, draft.otherNames),
    dataType: draft.dataType,
    ordinal: existingFields.length + index + 1,

    // ⚠ The server accepts a required new field only when the registry has no live entries
    // (`newFieldsMayBeRequired`: this is how key and composition fields are created). The form gives the flag
    // only for `entryCount === 0` (`RegistryFieldForm`); here it goes as the author entered it.
    isRequired: draft.isRequired,
    isKey: draft.isKey,
    lookupRegistryDefId: draft.dataType === 'Lookup' ? draft.lookupRegistryDefId : null,
    unitId: NumericFieldTypes.includes(draft.dataType) ? draft.unitId : null,
    // A new field without a chosen level - a field of all levels (`null`).
    ...(draft.levelCode === '' ? {} : { levelCode: draft.levelCode }),
    ...(draft.systemRole === '' ? {} : { systemRole: draft.systemRole }),
    // FR-8.16: composition (`relationKind`, `onParentDelete`; the composition field is required).
    ...compositionSave(draft),
  }));

  const saved: RegistryRuleSaveDto[] = rules.map((rule) => ({
    id: rule.id,
    code: rule.code.trim(),
    ruleKind: rule.ruleKind,
    expression: rule.expression.trim(),
    severity: rule.severity,
    messageL10n: withOtherLanguages(rule.message, language, rule.otherMessages),
    parametersJson: rule.parametersJson ?? null,
    isActive: rule.isActive,
  }));

  return { fields: [...existingFields, ...addedFields], rules: saved, reason: reason.trim() };
}

/**
 * An empty rule for the "add" form.
 *
 * @param ruleKind The rule kind; the server will not allow changing it after creation.
 */
export function emptyRule(ruleKind: RuleKind): RuleDraft {
  return {
    id: null,
    code: '',
    ruleKind,
    expression: '',
    severity: 'Error',
    message: '',
    isActive: true,
  };
}

/**
 * A new registry field in the editing state.
 *
 * ⛔ EXISTING fields do not get here — this is a draft only for what
 * is added in THIS session (`D2-202`: an existing field is shown, not
 * edited; this draft does not violate that decision because it describes only the new).
 *
 * ⚠ `isRequired` is available only while the registry has no live entries
 * (server: `newFieldsMayBeRequired`); otherwise `isFieldComplete(…, false)` blocks saving.
 *
 * ⚠ `name` is a string in ONE language (the interface language; the others are in `otherNames`), not the full
 * `LocalizedText` — the same simplified approach already adopted here for
 * `RuleDraft.message`. Full multilingual input (`LocalizedInput`,
 * `templates/ColumnEditor.tsx`) makes sense in a separate full-page form;
 * here the field is added in a table row, and the names in the other languages would likewise be entered
 * one after another, not all at once.
 */
export interface FieldDraft extends CompositionDraft {
  readonly code: string;
  readonly name: string;
  /** The names in the other languages, from the saved draft; they go back with every save. */
  readonly otherNames?: OtherLanguages | undefined;
  readonly dataType: FieldDataType;
  readonly isRequired: boolean;
  readonly isKey: boolean;
  readonly lookupRegistryDefId: number | null;
  readonly unitId: number | null;
  /** The level of a hierarchical registry the field belongs to (`''` - all levels). */
  readonly levelCode: string;
  /** What the field means for the application (`''` - an ordinary field). */
  readonly systemRole: string;
}

/** An empty new field for the "add" form. */
export function emptyField(dataType: FieldDataType = 'String'): FieldDraft {
  return {
    code: '',
    name: '',
    dataType,
    isRequired: false,
    isKey: false,
    lookupRegistryDefId: null,
    unitId: null,
    levelCode: '',
    systemRole: '',
  };
}

/** Whether the new field has a name in any language: one is enough, as everywhere else. */
export function hasFieldName(draft: FieldDraft): boolean {
  return draft.name.trim() !== '' || draft.otherNames !== undefined;
}

/**
 * Whether the new field is ready to save.
 *
 * ⛔ A `Lookup` field without a target is a field that offers nothing to choose:
 * the server does not forbid this directly (`lookupRegistryDefId` is simply
 * ignored for other types), but saving it would mean creating a column that
 * will never show a single option.
 *
 * ⚠ `mayBeRequired === false` (the registry already has entries): the server will reject a required new field
 * (`newFieldsMayBeRequired`), so we do not allow saving — and the form explains the reason.
 */
export function isFieldComplete(draft: FieldDraft, mayBeRequired = true): boolean {
  return (
    draft.code.trim().length > 0
    && (mayBeRequired || !draft.isRequired)
    && hasFieldName(draft)
    && (EditableFieldDataTypes as readonly string[]).includes(draft.dataType)
    && (draft.dataType !== 'Lookup' || draft.lookupRegistryDefId !== null)
  );
}
