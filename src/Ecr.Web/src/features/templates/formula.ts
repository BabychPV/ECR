import type { components } from '@/api/schema';
import type { ExpressionDialect } from '@/api/types';

/**
 * DTO aliases for formulas (`W5.3`).
 *
 * ⛔ Not in `@/api/types.ts` deliberately: this slice works in its own list of
 * files (`FormulaDefHandlers.cs`, `formulaApi.ts`, `formula.ts`,
 * `FormulaEditor.tsx`), while two neighbouring slices (`TableDef`+`ColumnDef`,
 * `RowDef`) extend the same version structure in parallel in isolated
 * working copies. `@/api/types.ts` is a shared file: an edit in it by
 * three slices at once would mean a merge conflict where there is no
 * REAL contradiction — just three different additions to the same
 * alias list. A direct reference to `components['schemas'][...]` here is
 * the same approach by which `@/api/types.ts` itself names types (D-137
 * allows an alias, and does not forbid it to live outside this file), only without
 * a shared point to compete for.
 */
export type FormulaDto = components['schemas']['FormulaDto'];
type SaveFormulaDefRequest = components['schemas']['SaveFormulaDefRequest'];
export type FormulaScope = components['schemas']['FormulaScope'];

/**
 * The formula draft in the editor (`W5.3`).
 *
 * ⚠ The target (`tableDefId`, `scope`, `target`) is NOT part of the form: it is determined by
 * the column or row the editor was opened on, not by the person. This distinguishes
 * a formula from a sheet (`SheetDraft`), where the code is indeed entered by the person: a formula
 * has no identity of its own at all (`FormulaDefHandlers.cs`) — the identity is the
 * target itself.
 */
export interface FormulaDraft {
  /** The table the target belongs to. */
  readonly tableDefId: number;
  /** `Column` or `Row`. */
  readonly scope: FormulaScope;
  /** `ColumnDefId` as a number as text for `Column`; `RowKey` for `Row`. */
  readonly target: string;
  readonly dialect: ExpressionDialect;
  readonly expression: string;
  /** Whether a formula already exists on this target — determines the form label. */
  readonly isNew: boolean;
}

/** An empty draft of a new formula on the given target. */
export function emptyFormulaDraft(
  tableDefId: number,
  scope: FormulaScope,
  target: string,
): FormulaDraft {
  return {
    tableDefId,
    scope,
    target,
    dialect: 'Template',
    expression: '',
    isNew: true,
  };
}

/**
 * A draft from an existing formula — for editing.
 *
 * ⚠ Accepts only `dialect`/`expression`, not the full `FormulaDto` —
 * a deliberate narrowing (not `Pick<FormulaDto, …>`): the call comes both from the real
 * `FormulaDto` (`saveFormula`/`formulaApi.ts`) and from
 * `TemplateColumnDto`/`TemplateRowDto` (`GET …/structure`), where the other fields
 * `FormulaDto` (`Id`, `TableDefId`, `Scope`, `ColumnDefId`, `RowDefId`)
 * are simply absent — the target address is passed anyway by the `tableDefId`/`scope`/
 * `target` parameters above. A fix of the 2026-09-23 defect: the "Formula" button on
 * reopening the dialog on a column/row with a saved formula
 * always built `emptyFormulaDraft`, so the editor showed an empty
 * expression, although the server had saved it at the first `PUT` (`FormulaEditor.tsx`
 * → `TemplateVersionPage.tsx`).
 */
export function draftOfFormula(
  tableDefId: number,
  scope: FormulaScope,
  target: string,
  formula: { dialect: ExpressionDialect; expression: string },
): FormulaDraft {
  return {
    tableDefId,
    scope,
    target,
    dialect: formula.dialect,
    expression: formula.expression,
    isNew: false,
  };
}

/** Body of the request `PUT …/formulas/{scope}/{target}`. */
export function formulaBody(draft: FormulaDraft): SaveFormulaDefRequest {
  return { dialect: draft.dialect, expression: draft.expression };
}

/** What exactly prevents saving the draft. */
export type FormulaBlocker = 'Expression';

/**
 * Why the draft cannot be saved yet; `null` — it can.
 *
 * ⛔ Not a copy of the server expression check: that one goes through
 * `ExpressionEditor`/`POST /expressions/validate` and checks SYNTAX and
 * references. Here is only emptiness — sending a request for "the field is not filled"
 * would mean waiting for the network where the answer is known at once.
 */
export function whyCannotSaveFormula(draft: FormulaDraft): FormulaBlocker | null {
  if (draft.expression.trim().length === 0) return 'Expression';

  return null;
}
