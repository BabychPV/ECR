import { apiFetch } from '@/api/client';
import type {
  CreatePeriodAccessRuleRequest,
  PeriodAccessRuleDto,
  UpdatePeriodAccessRuleRequest,
} from '@/api/types';
import type { CreatePeriodAccessRuleDraft, UpdatePeriodAccessRuleDraft } from './periodAccessRule';

/**
 * Звернення редактора правил доступу до періоду (`ФВ-2.15`, W5.4).
 *
 * ⛔ Three actions, not PUT-by-code/DELETE as in `sheetApi.ts`: in
 * `PeriodAccessRuleDef` there is no `Code` field, so `POST` creates a new rule,
 * and `PUT …/{id}` only changes an existing one — the detailed reason is in `periodAccessRule.ts`.
 */

/** Creates a new rule. */
export function createPeriodAccessRule(
  templateVersionId: number,
  draft: CreatePeriodAccessRuleDraft,
): Promise<PeriodAccessRuleDto> {
  return apiFetch<PeriodAccessRuleDto>(
    `/api/v1/template-versions/${String(templateVersionId)}/period-access-rules`,
    {
      method: 'POST',
      headers: { 'Content-Type': 'application/json' },
      body: JSON.stringify(createBody(draft)),
    },
  );
}

/** Changes the binding and behaviour of an existing rule. */
export function savePeriodAccessRule(
  templateVersionId: number,
  ruleId: number,
  draft: UpdatePeriodAccessRuleDraft,
): Promise<PeriodAccessRuleDto> {
  return apiFetch<PeriodAccessRuleDto>(
    `/api/v1/template-versions/${String(templateVersionId)}/period-access-rules/${String(ruleId)}`,
    {
      method: 'PUT',
      headers: { 'Content-Type': 'application/json' },
      body: JSON.stringify(updateBody(draft)),
    },
  );
}

/** Removes the rule (physically). */
export function deletePeriodAccessRule(templateVersionId: number, ruleId: number): Promise<void> {
  return apiFetch<void>(
    `/api/v1/template-versions/${String(templateVersionId)}/period-access-rules/${String(ruleId)}`,
    { method: 'DELETE' },
  );
}

/** Body of the request `POST …/period-access-rules`. */
function createBody(draft: CreatePeriodAccessRuleDraft): CreatePeriodAccessRuleRequest {
  return {
    ruleKind: draft.ruleKind,
    onOutOfWindow: draft.onOutOfWindow,
    sheetDefId: draft.sheetDefId,
    tableDefId: draft.tableDefId,
    roleId: draft.roleId,
    rowKind: draft.rowKind,
    fromSequence: draft.fromSequence,
    toSequence: draft.toSequence,
    sourceColumnDefId: draft.sourceColumnDefId,
    relativeOffset: draft.relativeOffset,
    conditionExpr: draft.conditionExpr.trim().length === 0 ? null : draft.conditionExpr.trim(),
  };
}

/** Body of the request `PUT …/period-access-rules/{id}`. */
function updateBody(draft: UpdatePeriodAccessRuleDraft): UpdatePeriodAccessRuleRequest {
  return {
    onOutOfWindow: draft.onOutOfWindow,
    sheetDefId: draft.sheetDefId,
    tableDefId: draft.tableDefId,
    roleId: draft.roleId,
    rowKind: draft.rowKind,
  };
}
