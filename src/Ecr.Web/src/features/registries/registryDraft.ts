import { apiFetch, EcrApiError } from '@/api/client';
import type { components } from '@/api/schema';
import type { RegistryRuleDto } from '@/api/types';
import {
  EditableFieldDataTypes,
  sumRuleParameters,
  toDraft,
  type FieldDataType,
  type FieldDraft,
  type OtherLanguages,
  type RuleDraft,
} from './definition';
import { compositionFromSave } from './rc816/composition';

/** Draft of a registry description (`BE-24` step 2). */
type RegistryDraftDto = components['schemas']['RegistryDefinitionDraftDto'];

/** Draft state: the published version + the draft itself or `null`. */
type RegistryDraftState = components['schemas']['RegistryDefinitionDraftStateResponse'];

/** Body of `PUT …/definition/draft`. */
type SaveRegistryDraftRequest = components['schemas']['SaveRegistryDefinitionDraftRequest'];

/** Body of the direct `PUT …/definition` — the same as the draft content. */
type SaveRegistryDefinition = components['schemas']['SaveRegistryDefinitionDto'];

/** Publish response: the new version of the published description. */
type RegistryDefinitionVersion = components['schemas']['RegistryDefinitionVersionResponse'];

/**
 * The draft query key.
 *
 * ⚠ It starts with `'registries'` deliberately: `queryKeys.registries.all()` is
 * the prefix, and a publication that invalidates the whole domain wipes the draft too.
 * A first element of its own would leave the draft in the cache after it was already
 * published — i.e. the "there is an unsaved draft" banner would hang over a description
 * in which it is no longer a draft.
 *
 * @param code The registry code.
 */
export function registryDraftKey(code: string): readonly ['registries', 'definitionDraft', string] {
  return ['registries', 'definitionDraft', code] as const;
}

/*
 * ⛔ The address is written in full in EACH function — the same argument as in
 * `api.ts`: the guard `Кожна_дія_сервера_має_споживача_в_інтерфейсі` looks for
 * the literal `/api/v1/…` together with the method in the window right after it.
 */

/**
 * Reads the description draft; `draft === null` — there is no draft.
 *
 * @param code The registry code.
 */
export function getRegistryDraft(code: string): Promise<RegistryDraftState> {
  return apiFetch<RegistryDraftState>(
    `/api/v1/registries/${encodeURIComponent(code)}/definition/draft`,
  );
}

/**
 * Saves the draft. The published description does not change.
 *
 * @param code The registry code.
 * @param body The full form state with the reason and the draft version.
 * @param definitionVersion The version of the DESCRIPTION the form was built from (not from the draft response): goes into
 *   `If-Match`; a different one on the server — `409 definitionChanged` (the description was changed after reading), without the header — `422`.
 */
export function saveRegistryDraft(
  code: string,
  body: SaveRegistryDraftRequest,
  definitionVersion: number,
): Promise<RegistryDraftDto> {
  return apiFetch<RegistryDraftDto>(
    `/api/v1/registries/${encodeURIComponent(code)}/definition/draft`,
    {
      method: 'PUT',
      headers: { 'If-Match': `"${definitionVersion}"` },
      body: JSON.stringify(body),
    },
  );
}

/**
 * Saves the description and publishes it at once, bypassing the draft.
 *
 * ⛔ This is the DIRECT `PUT …/definition` — the same one the constructor used
 * before step 2. It did not go anywhere, but now requires BOTH rights
 * (`Registry.EditDefinition` together with `Registry.Publish`), and that is why it stayed
 * a separate action, not a "quick save": one action that changes the published
 * description immediately is available only to someone who has the right to publish anyway.
 *
 * ⚠ The main constructor path is the draft. This action exists for the case when
 * there is no draft and creating one makes no sense: the author described the change and
 * has the right to release it.
 *
 * @param code The registry code.
 * @param body The full form state with the reason.
 * @param definitionVersion The description version shown to the person: goes into `If-Match`; a different one on the server —
 *   `409 definitionChanged` (the description was changed after reading). Without the header the server refuses `422`.
 */
export function saveAndPublishRegistryDefinition(
  code: string,
  body: SaveRegistryDefinition,
  definitionVersion: number,
): Promise<RegistryDefinitionVersion> {
  return apiFetch<RegistryDefinitionVersion>(
    `/api/v1/registries/${encodeURIComponent(code)}/definition`,
    {
      method: 'PUT',
      headers: { 'If-Match': `"${definitionVersion}"` },
      body: JSON.stringify(body),
    },
  );
}

/**
 * Publishes the draft — the `Registry.Publish` right, separate from the right to edit.
 *
 * @param code The registry code.
 * @param rowVersion The version of the draft being published.
 */
export function publishRegistryDefinition(
  code: string,
  rowVersion: string,
): Promise<RegistryDefinitionVersion> {
  return apiFetch<RegistryDefinitionVersion>(
    `/api/v1/registries/${encodeURIComponent(code)}/definition/publish`,
    { method: 'POST', body: JSON.stringify({ rowVersion }) },
  );
}

/**
 * Cancels the draft without publishing.
 *
 * ⛔ `rowVersion` goes through `encodeURIComponent`, and this is not cosmetic: the version is
 * base64, and it may contain `+`, while in a query string `+` means a SPACE. The server
 * compares the version literally (`RegistryDraft.RequireVersion`), so a draft with
 * a plus in the version would answer `409` on every cancel — and the reason
 * ("someone else's version") would name not what actually happened.
 *
 * @param code The registry code.
 * @param rowVersion The version of the draft being cancelled.
 */
export function discardRegistryDraft(code: string, rowVersion: string): Promise<void> {
  return apiFetch<void>(
    `/api/v1/registries/${encodeURIComponent(code)}/definition/draft?rowVersion=${encodeURIComponent(rowVersion)}`,
    { method: 'DELETE' },
  );
}

const DraftChangedKey = 'err.ECR-REG-0409.definitionDraftChanged';
const DraftStaleKey = 'err.ECR-REG-0409.definitionDraftStale';
const DefinitionChangedKey = 'err.ECR-REG-0409.definitionChanged';
const DraftMissingKey = 'err.ECR-REG-0404.definitionDraft';

/** A refusal this screen explains itself, rather than passing to the general banner. */
export type DraftConflict =
  | { readonly kind: 'changed' }

  /** Direct `PUT …/definition`: the description was changed after it was opened (`If-Match`). */
  | { readonly kind: 'definitionChanged' }

  /** The description was changed BYPASSING the draft: the draft stays on screen. */
  | { readonly kind: 'stale'; readonly baseVersion: string; readonly currentVersion: string }

  /** The draft is already gone — it was published or cancelled from another tab. */
  | { readonly kind: 'missing' };

function messageKeyOf(error: unknown): string | null {
  if (!(error instanceof EcrApiError)) return null;
  const key = error.problem.extensions2?.['messageKey'];
  return typeof key === 'string' ? key : null;
}

function textOf(error: EcrApiError, name: string): string {
  const value = error.problem.extensions2?.[name];
  return typeof value === 'string' ? value : '';
}

/**
 * Parses a draft refusal; `null` — the refusal is not about the draft.
 *
 * ⛔ Distinguished by `messageKey`, not by `errorCode`: under `ECR-REG-0409`
 * live both `definitionDraftChanged` (someone else's version — the edit must be re-read)
 * and `definitionDraftStale` (the description changed bypassing the draft — the decision is the person's).
 * These are TWO different next actions, and reducing them to one "conflict" would mean
 * offering the wrong one.
 *
 * @param error The mutation refusal.
 */
export function draftConflictOf(error: unknown): DraftConflict | null {
  const key = messageKeyOf(error);
  if (key === null || !(error instanceof EcrApiError)) return null;

  if (key === DraftChangedKey) return { kind: 'changed' };
  if (key === DefinitionChangedKey) return { kind: 'definitionChanged' };
  if (key === DraftMissingKey) return { kind: 'missing' };

  if (key === DraftStaleKey) {
    return {
      kind: 'stale',
      baseVersion: textOf(error, 'baseVersion'),
      currentVersion: textOf(error, 'currentVersion'),
    };
  }

  return null;
}

type LocalizedText = components['schemas']['LocalizedText'];

function localizedText(text: LocalizedText | undefined, language: string): string {
  return text?.values?.[language] ?? '';
}

/** The texts in the other languages; `undefined` - there are none. */
function otherLanguages(text: LocalizedText | undefined, language: string): OtherLanguages | undefined {
  const others = Object.entries(text?.values ?? {}).filter(([key, value]) => key !== language && value.trim() !== '');
  return others.length === 0 ? undefined : Object.fromEntries(others);
}

function fieldDataType(value: string): FieldDataType {
  return (EditableFieldDataTypes as readonly string[]).includes(value)
    ? (value as FieldDataType)
    : 'String';
}

/**
 * Draft rules in a form suitable for editing.
 *
 * ⚠ The WHOLE list is taken, not only new rules: the draft stores the full
 * form state (`SaveRegistryDefinitionDraftRequest`), and showing the rules of the
 * published version over it would erase an edit the person already
 * saved.
 *
 * @param draft The draft from the server.
 * @param language The language whose label the form shows.
 * @param published The rules in force. A draft from before the parameters were sent back has none: the server keeps those of a sum rule whose
 * condition is the same (`RegistryRuleCompiler.WithStoredParameters`), and the form must not say that they are lost.
 */
export function draftRules(draft: RegistryDraftDto, language: string, published: readonly RegistryRuleDto[]): RuleDraft[] {
  const stored = (rule: RegistryDraftDto['rules'][number]): string | null => {
    const now = published.find((item) => item.id === rule.id);
    return now !== undefined && now.expression === rule.expression && sumRuleParameters(toDraft(now, language)) !== null
      ? now.parametersJson
      : null;
  };
  return draft.rules.map((rule) => ({
    id: rule.id,
    code: rule.code,
    ruleKind: rule.ruleKind,
    expression: rule.expression,
    severity: rule.severity,
    message: localizedText(rule.messageL10n, language),
    otherMessages: otherLanguages(rule.messageL10n, language),
    isActive: rule.isActive,
    parametersJson: rule.parametersJson ?? stored(rule),
  }));
}

/**
 * New draft fields — those with `id === null`.
 *
 * ⛔ Existing fields are filtered out deliberately: the form does not edit them (`D2-202`), but
 * shows them from the published description. Letting them into the new-fields draft would mean
 * sending them again on the next save, already under `id === null`, i.e.
 * as duplicates.
 *
 * @param draft The draft from the server.
 * @param language The language in which the field name was entered.
 */
export function draftNewFields(draft: RegistryDraftDto, language: string): FieldDraft[] {
  return draft.fields
    .filter((field) => field.id === null)
    .map((field) => ({
      code: field.code,
      name: localizedText(field.nameL10n, language),
      otherNames: otherLanguages(field.nameL10n, language),
      dataType: fieldDataType(field.dataType),
      isRequired: field.isRequired,
      isKey: field.isKey,
      lookupRegistryDefId: field.lookupRegistryDefId,
      unitId: field.unitId,
      levelCode: field.levelCode ?? '',
      systemRole: field.systemRole ?? '',
      ...compositionFromSave(field),
    }));
}
