import { apiFetch } from '@/api/client';
import type { FormulaDraft, FormulaDto, FormulaScope } from './formula';
import { formulaBody } from './formula';

/**
 * Calls of the formula editor (`W5.3`).
 *
 * ⛔ The next vertical slice of template structure authoring via the API, modelled
 * on `sheetApi.ts` (W5.0). Before this a column or row formula could be created
 * only by an offline test data generator or a test directly through the domain
 * constructor: in the web UI there was no way to bind an expression to a
 * column or row, only to check it ISOLATED (`/expressions/validate`,
 * `ExpressionsPage`).
 *
 * ⚠ The address is `(tableDefId, scope, target)`, not a code: a formula has no own
 * identity apart from the column or row it computes. `target` means
 * DIFFERENT things depending on `scope`: `ColumnDefId` as a number for `Column`, `RowKey`
 * as text for `Row` — `RowDef.Id` is not suitable, because the version structure does not
 * show it to the client at all (`FormulaDefHandlers.cs`).
 */

/** Writes a formula; creates it if the target has none yet. */
export function saveFormula(templateVersionId: number, draft: FormulaDraft): Promise<FormulaDto> {
  return apiFetch<FormulaDto>(
    `/api/v1/template-versions/${String(templateVersionId)}/tables/${String(draft.tableDefId)}/formulas/${routeScope(draft.scope)}/${encodeURIComponent(draft.target)}`,
    {
      method: 'PUT',
      headers: { 'Content-Type': 'application/json' },
      body: JSON.stringify(formulaBody(draft)),
    },
  );
}

/** Прибирає формулу з чернетки (м'яко, `ФВ-7.6`). */
export function deleteFormula(
  templateVersionId: number,
  tableDefId: number,
  scope: FormulaScope,
  target: string,
): Promise<void> {
  return apiFetch<void>(
    `/api/v1/template-versions/${String(templateVersionId)}/tables/${String(tableDefId)}/formulas/${routeScope(scope)}/${encodeURIComponent(target)}`,
    { method: 'DELETE' },
  );
}

/**
 * The route segment for the formula scope.
 *
 * ⚠ The server accepts only lower case (`tables/{tableDefId}/formulas/{scope}/{target}`,
 * restricted by `regex(^(column|row)$)` in `TemplateVersionsController`), while the DTO
 * `FormulaScope` is `PascalCase` (`Column`/`Row`/`Cell`), because it is the same
 * type as in the C# enum. Two styles for one value cannot be avoided here:
 * one lives in the URL address, the other — in the data form.
 */
function routeScope(scope: FormulaScope): 'column' | 'row' {
  return scope === 'Column' ? 'column' : 'row';
}
