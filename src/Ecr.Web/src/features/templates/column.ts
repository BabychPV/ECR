import type { components } from '@/api/schema';
import type { LocalizedValue } from '@/shared/ui/LocalizedInput';
import { normalizeDecimal } from '@/shared/format';
import { type StyleDraft, whyCannotSaveStyle } from './style';

/**
 * Draft of a table column in the editor (`W5.2`, the second vertical slice
 * of template structure authoring — modelled on `sheet.ts` (`FR-2.1`, `W5.0`)).
 */

/**
 * Aliases of generated types (`D-137`, `src/api/types.ts`).
 *
 * ⚠ Not via `src/api/types.ts`: that file is outside the SCOPE of the W5.2 slice (see the agent
 * report), so the aliases are named here — just as legitimate as there, because
 * `type X = Schemas['X']` does not declare shapes, it only gives a short name to what is already
 * declared in `schema.d.ts` (the lint rule allows exactly this).
 */
type Schemas = components['schemas'];

/** Column data type — mirrors `Ecr.Domain.Enums.CellDataType`. */
export type CellDataType = Schemas['CellDataType'];

/**
 * Types a person chooses in the document header field form (`HeaderFieldEditor.tsx`).
 *
 * ⛔ `Formula`/`Calculated` MUST NOT be added here: the constructor of
 * `HeaderFieldDef` (domain, `HeaderFieldDef.cs`) rejects both types
 * unconditionally, with the error `ECR-TMPL-0422`
 * (`err.ECR-TMPL-0422.headerFieldTypeNotAllowed`) — the document header
 * stores an ENTERED value, it does not COMPUTE it, and there is no calculation
 * mechanism (formula, methodology binding) for a header field in the domain.
 * Unlike a table column (`EditableColumnDataTypes` below),
 * this is not a matter of form — the server will never accept such a request.
 */
export const EditableDataTypes: readonly CellDataType[] = [
  'String',
  'Int',
  'Decimal',
  'Bool',
  'Date',
  'Lookup',
  'Unit',
];

/**
 * Types a person chooses in the table column form (`ColumnEditor.tsx`).
 *
 * ⚠ Earlier `Formula`/`Calculated` were not here — the comment above the array
 * claimed that such columns are created by the "engine" through
 * `ColumnDef.IsComputed`, not by this form. That turned out to be false: the column type
 * is immutable AFTER creation (`ColumnEditor.tsx`, `disabled={!draft.isNew}`),
 * and the server refuses to attach a formula to a column created as `Decimal`
 * (`err.ECR-TMPL-4227.formulaOnManualColumn`,
 * `FormulaDefHandlers.cs:269-281`) — it is exactly what tells the configurator "create
 * a column of type Formula" (the type cannot be changed), which the form without this line
 * did not let choose at all. A column of such a type must be created BY THIS form;
 * the value source (the formula itself / the methodology output binding) is added as a
 * SEPARATE step AFTER publication (`PublishChecks.cs:547-579`,
 * `ECR-TMPL-4226`). The server accepts both types when creating a column
 * (`tests/Ecr.Scenarios.Tests/DataEntryScenarios.cs:1112-1119` — Calculated,
 * `:1145-1155` — Formula).
 *
 * ⚠ NOT the same list as `EditableDataTypes` above: a document header field
 * does not support computed types at all (see the comment there), so
 * the extension is a separate array, not a shared one.
 */
export const EditableColumnDataTypes: readonly CellDataType[] = [
  ...EditableDataTypes,
  'Formula',
  'Calculated',
];

/** The column in the response of `PUT …/tables/{tableId}/columns/{code}`. */
export type ColumnDefDto = Schemas['ColumnDefDto'];

/** Body of the request `PUT …/tables/{tableId}/columns/{code}`. */
type SaveColumnDefRequest = Schemas['SaveColumnDefRequest'];

/**
 * The column draft in the editor.
 *
 * ⛔ X-02 (fourth UX round): the draft of an EXISTING column is built only by
 * `columnDraftOf` from the FULL response `GET …/tables/{tableId}/columns/{code}`.
 * Before that it was built from the structure `TemplateColumnDto`, which does not carry
 * precision, unit, registry, filter, default value and style —
 * and `PUT` (a full replacement, `D2-147`) erased them on every repeated
 * save, while the form itself warned "Saving will clear them". Now
 * an unchanged field goes back unchanged, and there is nothing to warn about.
 */
export interface ColumnDraft {
  readonly code: string;
  readonly headerL10n: LocalizedValue;
  readonly ordinal: number | null;
  readonly dataType: CellDataType;
  readonly isRequired: boolean;
  readonly isReadOnly: boolean;
  readonly isHidden: boolean;

  /** F193: whether the page shows the total under the column. */
  readonly showTotal: boolean;
  readonly precision: number | null;
  readonly scale: number | null;
  readonly defaultValue: string;
  readonly displayFormat: string;
  readonly lookupRegistryDefId: number | null;

  /**
   * A registry narrowing list. The form does not edit it — it only carries the stored
   * value back so that `PUT` does not erase it (X-02: `null` always went here).
   */
  readonly lookupFilter: string | null;
  readonly unitId: number | null;

  /** Default width, px (D-234); `null` — the default for the data type. */
  readonly widthPx: number | null;

  /**
   * The column month 1..12 (PS-P1C); `null` — the column is not bound to a month.
   * The `isMonthColumn` flag is not stored separately: it is exactly "`monthNumber`
   * is set", so a contradictory state (a flag without a month and vice versa, which the
   * server rejects with `ECR-TMPL-0422`) cannot be created by the form.
   */
  readonly monthNumber: number | null;

  /**
   * The choice of a result for a month column (`ColumnResultField`); `null` — not touched, so nothing is sent. It is not a part of the
   * column `PUT`: `saveColumn` writes it after the column, because the link takes the month of the saved column.
   */
  readonly result: { readonly name: string; readonly wholeGroup: boolean } | null;
  readonly isNew: boolean;

  /**
   * Display style (the registry-lookup / cell-style directive, Part B, PR
   * B1) — the identifier of an already SAVED `StyleDef`; `null` — a column without
   * a style. Independent of {@link style} below: this is what the server already knows,
   * `style` — what this form session edits RIGHT NOW.
   */
  readonly styleId: number | null;

  /**
   * The style draft edited TOGETHER with the column in this form; `null` —
   * the "own style" switch is off (the column stays without a style, or with the
   * old {@link styleId}, if there was one). It is not persisted by itself:
   * `saveColumn` (`columnApi.ts`) saves IT first (`PUT …/styles/{code}`),
   * and only then the column with the obtained `styleId`.
   */
  readonly style: StyleDraft | null;
}

/** An empty draft of a new column. */
export function emptyColumnDraft(nextOrdinal: number): ColumnDraft {
  return {
    code: '',
    headerL10n: {},
    ordinal: nextOrdinal,
    dataType: 'Decimal',
    isRequired: false,
    isReadOnly: false,
    isHidden: false,
    showTotal: true,
    precision: null,
    scale: null,
    defaultValue: '',
    displayFormat: '',
    lookupRegistryDefId: null,
    lookupFilter: null,
    unitId: null,
    widthPx: null,
    monthNumber: null,
    result: null,
    styleId: null,
    style: null,
    isNew: true,
  };
}

/**
 * A draft from an existing column — for editing.
 *
 * @param full The full response `GET …/tables/{tableId}/columns/{code}` — the same
 * fields that `PUT` accepts, so saving without edits changes nothing.
 */
export function columnDraftOf(full: ColumnDefDto): ColumnDraft {
  return {
    code: full.code,
    headerL10n: { ...(full.headerL10n.values ?? {}) },
    ordinal: full.ordinal,
    dataType: full.dataType,
    isRequired: full.isRequired,
    isReadOnly: full.isReadOnly,
    isHidden: full.isHidden,
    showTotal: full.showTotal !== false,
    precision: full.precision,
    scale: full.scale,
    defaultValue: full.defaultValue ?? '',
    displayFormat: full.displayFormat ?? '',
    lookupRegistryDefId: full.lookupRegistryDefId,
    lookupFilter: full.lookupFilter,
    unitId: full.unitId,
    widthPx: full.widthPx ?? null,
    monthNumber: full.isMonthColumn === true ? (full.monthNumber ?? null) : null,
    result: null,
    styleId: full.styleId,
    style: null,
    isNew: false,
  };
}

/**
 * Whether a column of this type has a COLUMN unit (R-07).
 *
 * ⚠ Mirrors `ColumnDef.SetUnit` on the server: a column of type `Unit` carries the
 * unit per ROW (`doc.CellValue.ValueUnitId`), and the domain rejects a column unit
 * for it (`err.ECR-TMPL-0422.unitColumnHasRowUnit`). Among the rest a unit makes
 * sense only for numbers — no report would explain it for a string or a date.
 */
export function columnTakesUnit(dataType: CellDataType): boolean {
  return dataType === 'Decimal' || dataType === 'Int' || dataType === 'Formula' || dataType === 'Calculated';
}

/**
 * Whether a column of this type accepts a COLUMN formula.
 *
 * ⚠ Mirrors ColumnDef.IsComputed, by which the server refuses a formula on a manual-entry column
 * (FormulaDefHandlers.RequireComputedColumn, err.ECR-TMPL-4227.formulaOnManualColumn): only
 * Formula (a template expression) and Calculated (a methodology output) are computed. p3-1110: the constructor offered "Formula" on
 * any column, and the refusal came only on save.
 */
export function columnTakesFormula(dataType: string): boolean {
  return dataType === 'Formula' || dataType === 'Calculated';
}

/**
 * Whether to show the "Formula" action on a constructor column: the column is computed — or it ALREADY has a formula
 * (inherited on a manual-entry column): the server allows removing it (DeleteFormulaDefHandler without
 * RequireComputedColumn), and hiding the action would make such a formula uncorrectable.
 */
export function columnOffersFormula(column: { readonly dataType: string; readonly formulaExpression: string | null }): boolean {
  return columnTakesFormula(column.dataType) || column.formulaExpression !== null;
}

/**
 * What exactly prevents saving the draft.
 *
 * ⛔ Q-336 (`table.ts`) split the same blocker into `CodeEmpty` and
 * `CodeInvalid` — here is the same reason: `'Code'` as one value covered both an
 * empty field and a code with invalid characters, so the message "give the code
 * a code" did not change when the cause was actually the characters, not an empty
 * field.
 */
export type ColumnBlocker =
  | 'CodeEmpty'
  | 'CodeInvalid'
  | 'Header'
  | 'Scale'
  | 'Width'
  | 'Month'
  | 'StyleCode'
  | 'StyleFontSize';

/** Why the draft cannot be saved yet; `null` — it can. */
export function whyCannotSaveColumn(draft: ColumnDraft): ColumnBlocker | null {
  if (draft.code.trim().length === 0) return 'CodeEmpty';
  if (!/^[A-Za-z][A-Za-z0-9_]{0,63}$/.test(draft.code)) return 'CodeInvalid';

  if (Object.values(draft.headerL10n).every((text) => text.trim().length === 0)) return 'Header';

  // ⚠ Mirrors `ColumnDef.SetNumericFormat`: the server would reject the same,
  // the form just does not send over the network what will surely come back as a refusal.
  if (draft.precision !== null && draft.scale !== null && draft.scale > draft.precision) return 'Scale';

  // ⚠ Mirrors `ColumnDef.SetWidth`: an integer 40..800 px (D-234).
  if (draft.widthPx !== null && (!Number.isInteger(draft.widthPx) || draft.widthPx < 40 || draft.widthPx > 800)) {
    return 'Width';
  }

  // ⚠ Mirrors `ColumnDef.SetMonth`: the month is an integer 1..12 (PS-P1C).
  if (draft.monthNumber !== null && (!Number.isInteger(draft.monthNumber) || draft.monthNumber < 1 || draft.monthNumber > 12)) {
    return 'Month';
  }

  // ⛔ The registry-lookup / cell-style directive, PR B1: the "own
  // style" switch is on (`draft.style !== null`), and the style code is still invalid —
  // saving the column is blocked TOGETHER with the style: `saveColumn` sends the style
  // FIRST (`columnApi.ts`), and an invalid code there would give a raw server refusal
  // instead of this one, clear at once on the form.
  if (draft.style !== null && whyCannotSaveStyle(draft.style) !== null) return 'StyleCode';

  /*
   * ⛔ The font size is a contract `decimal`, and the field is now textual
   * (`StyleEditor.tsx`): "not a number" became a possible state that `NumberInput`
   * simply did not let be entered. Without this check `12pt` would go into
   * `PUT …/styles/{code}` and come back as a raw server refusal — and `saveColumn`
   * sends the style FIRST (`columnApi.ts`), so the column would not be saved either.
   *
   * ⚠ `fontSize === null` does not get here deliberately: the contract reads `null` as
   * "the theme default size", i.e. it is a filled value, not emptiness.
   *
   * ⚠ The check is here, not in `whyCannotSaveStyle`: that file is being edited by another
   * session now (see the report), and two edits in one file would cost a conflict.
   */
  if (
    draft.style !== null &&
    draft.style.fontSize !== null &&
    normalizeDecimal(draft.style.fontSize) === null
  ) {
    return 'StyleFontSize';
  }

  return null;
}

/** Body of the request `PUT …/tables/{tableId}/columns/{code}`. */
export function columnBody(draft: ColumnDraft): SaveColumnDefRequest {
  return {
    headerL10n: draft.headerL10n,
    ordinal: draft.ordinal,
    dataType: draft.dataType,
    isRequired: draft.isRequired,
    isReadOnly: draft.isReadOnly,
    isHidden: draft.isHidden,
    showTotal: draft.showTotal,
    precision: draft.precision,
    scale: draft.scale,
    defaultValue: draft.defaultValue.trim().length === 0 ? null : draft.defaultValue.trim(),
    displayFormat: draft.displayFormat.trim().length === 0 ? null : draft.displayFormat.trim(),

    // ⛔ The registry-lookup / cell-style directive, PR B1: earlier `null` always went
    // here — no code in the application could write `ColumnDef.StyleId`
    // at all, because there was nothing to CREATE it with. `saveColumn` (`columnApi.ts`)
    // substitutes the REAL, just-saved `styleId` for this field
    // when the form carries a style draft (`draft.style !== null`) — what stays here
    // is what is already persistent (the existing `styleId`, or `null` if there was
    // never a style).
    styleId: draft.styleId,
    lookupRegistryDefId: draft.lookupRegistryDefId,
    lookupFilter: draft.lookupFilter,
    unitId: columnTakesUnit(draft.dataType) ? draft.unitId : null,
    widthPx: draft.widthPx,
    isMonthColumn: draft.monthNumber !== null,
    monthNumber: draft.monthNumber,
  };
}
