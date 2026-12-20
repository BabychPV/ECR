import type {
  OutOfWindowBehavior,
  PeriodAccessRuleDto,
  PeriodAccessRuleKind,
  RowKind,
} from '@/api/types';

/**
 * Period access rules (`ФВ-2.15`, W5.4).
 *
 * ⛔ Three actions (Create/Save/Delete), not two (PUT-by-code/DELETE), as in
 * `sheet.ts`/`validationRule.ts`: `PeriodAccessRuleDef` has no `Code` field and
 * no unique index — the only address the entity has at all is
 * the `id` assigned by the database already AFTER creation (more in
 * `PeriodAccessRuleHandlers.cs` on the server). So there is no single
 * "draft" here: creation (`CreateDraft`) and editing an existing rule
 * (`UpdateDraft`, addressed by a separately known `id`) are different forms.
 */

export const PeriodAccessRuleKinds: readonly PeriodAccessRuleKind[] = [
  'AlwaysReadOnly',
  'HeaderRows',
  'EditablePeriodOnly',
  'RelativeWindow',
  'SourceWindow',
  'Expression',
];

/**
 * The behaviour outside the access window — without `Hide`.
 *
 * ⛔ `Hide` is deliberately excluded from the list for the form, although the domain list
 * contains it (for existing rows, `H-1`): the rule constructor on the server
 * rejects it for a NEW rule (`ФВ-2.16`) — a variant shown here that the
 * server would reject anyway is worse than an absent one.
 */
export const OutOfWindowBehaviors: readonly Exclude<OutOfWindowBehavior, 'Hide'>[] = [
  'ReadOnly',
  'Warn',
  'AllowWithConfirmation',
];

export const RowKinds: readonly Exclude<RowKind, null>[] = ['Group', 'Item', 'Balance', 'Note', 'Header'];

/** A draft of a new rule in the editor. */
export interface CreatePeriodAccessRuleDraft {
  readonly ruleKind: PeriodAccessRuleKind;
  readonly onOutOfWindow: Exclude<OutOfWindowBehavior, 'Hide'>;
  readonly sheetDefId: number | null;
  readonly tableDefId: number | null;
  readonly roleId: number | null;
  readonly rowKind: RowKind | null;
  readonly fromSequence: number | null;
  readonly toSequence: number | null;
  readonly sourceColumnDefId: number | null;
  readonly relativeOffset: number | null;
  readonly conditionExpr: string;
}

/** An empty draft of a new rule. */
export function emptyPeriodAccessRuleDraft(): CreatePeriodAccessRuleDraft {
  return {
    ruleKind: 'AlwaysReadOnly',
    onOutOfWindow: 'ReadOnly',
    sheetDefId: null,
    tableDefId: null,
    roleId: null,
    rowKind: null,
    fromSequence: null,
    toSequence: null,
    sourceColumnDefId: null,
    relativeOffset: null,
    conditionExpr: '',
  };
}

/** What exactly prevents creating the rule. */
export type PeriodAccessRuleBlocker = 'Target' | 'SourceColumn' | 'RelativeOffset' | 'Condition';

/**
 * Why the draft cannot be sent yet; `null` — it can.
 *
 * ⛔ Not a copy of the server rules: the server rejects the same
 * (`CK_PAR_Target`/`CK_PAR_Kind`) by itself, the form just does not send over the network what will
 * surely come back as a refusal.
 */
export function whyCannotCreatePeriodAccessRule(
  draft: CreatePeriodAccessRuleDraft,
): PeriodAccessRuleBlocker | null {
  if (draft.sheetDefId === null && draft.tableDefId === null) return 'Target';
  if (draft.ruleKind === 'SourceWindow' && draft.sourceColumnDefId === null) return 'SourceColumn';
  if (draft.ruleKind === 'RelativeWindow' && (draft.relativeOffset === null || draft.relativeOffset <= 0)) {
    return 'RelativeOffset';
  }
  if (draft.ruleKind === 'Expression' && draft.conditionExpr.trim().length === 0) return 'Condition';

  return null;
}

/** A draft for editing an existing rule — by a known `id`. */
export interface UpdatePeriodAccessRuleDraft {
  readonly onOutOfWindow: Exclude<OutOfWindowBehavior, 'Hide'>;
  readonly sheetDefId: number | null;
  readonly tableDefId: number | null;
  readonly roleId: number | null;
  readonly rowKind: RowKind | null;
}

/**
 * A draft for editing from an existing rule.
 *
 * ⚠ `onOutOfWindow` of an existing rule may theoretically be `Hide` (an outdated
 * row, `H-1`): the form shows it as `ReadOnly` — the same "forbid"
 * that `Hide` was — and does not show a variant that is not in the form list.
 */
export function updatePeriodAccessRuleDraftOf(rule: PeriodAccessRuleDto): UpdatePeriodAccessRuleDraft {
  return {
    onOutOfWindow: rule.onOutOfWindow === 'Hide' ? 'ReadOnly' : rule.onOutOfWindow,
    sheetDefId: rule.sheetDefId,
    tableDefId: rule.tableDefId,
    roleId: rule.roleId,
    rowKind: rule.rowKind,
  };
}
