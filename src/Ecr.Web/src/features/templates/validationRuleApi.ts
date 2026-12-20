import { apiFetch } from '@/api/client';
import type { SaveValidationRuleRequest, ValidationRuleDto } from '@/api/types';
import type { ValidationRuleDraft } from './validationRule';

/**
 * Звернення редактора правил валідації (W5.4, продовження `ФВ-2.1` на
 * `ValidationRule`, modelled on `sheetApi.ts`).
 *
 * ⚠ A rule is addressed by the TABLE (`tableDefId`) and the code, not by the code alone:
 * a rule code is unique only within one table
 * (`UQ_ValidationRule` on `(TableDefId, Code)`).
 */

/**
 * Writes a rule; creates it if the code does not exist in this table yet.
 *
 * ⚠ `PUT`, not `POST`: the rule address is the code within a table, and the
 * caller sets it (`D2-147`) — the same shape as `saveSheet`.
 */
export function saveValidationRule(
  templateVersionId: number,
  tableDefId: number,
  draft: ValidationRuleDraft,
): Promise<ValidationRuleDto> {
  return apiFetch<ValidationRuleDto>(
    `/api/v1/template-versions/${String(templateVersionId)}/tables/${String(tableDefId)}/validation-rules/${encodeURIComponent(draft.code)}`,
    {
      method: 'PUT',
      headers: { 'Content-Type': 'application/json' },
      body: JSON.stringify(ruleBody(draft)),
    },
  );
}

/**
 * Table rules (X-15): the dialog shows them as a list and deletes the chosen one —
 * before that deletion went by a code typed from memory that the screen did not show.
 */
export function listValidationRules(templateVersionId: number, tableDefId: number): Promise<ValidationRuleDto[]> {
  return apiFetch<ValidationRuleDto[]>(
    `/api/v1/template-versions/${String(templateVersionId)}/tables/${String(tableDefId)}/validation-rules`,
  );
}

/** The {@link listValidationRules} query key — local, the only consumer is next to it. */
export function validationRulesKey(
  templateVersionId: number,
  tableDefId: number,
): readonly ['templates', 'validationRules', number, number] {
  return ['templates', 'validationRules', templateVersionId, tableDefId] as const;
}

/** Removes a rule from a draft table (physically). */
export function deleteValidationRule(
  templateVersionId: number,
  tableDefId: number,
  code: string,
): Promise<void> {
  return apiFetch<void>(
    `/api/v1/template-versions/${String(templateVersionId)}/tables/${String(tableDefId)}/validation-rules/${encodeURIComponent(code)}`,
    { method: 'DELETE' },
  );
}

/** Body of the request `PUT …/validation-rules/{code}`. */
function ruleBody(draft: ValidationRuleDraft): SaveValidationRuleRequest {
  return {
    severity: draft.severity,
    scope: draft.scope,
    expression: draft.expression.trim(),
    messageL10n: draft.messageL10n,
    columnDefId: draft.columnDefId,
    isActive: draft.isActive,
  };
}
