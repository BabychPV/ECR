import type { TemplateTable } from '@/features/templates/ctor/ctorModel';
import { localized } from '@/shared/i18n/localized';
import type { PermitRefreshResult } from '../api/bindingsRuntimeApi';
import type { PermitBinding, PermitPreviewWarning, SavePermitBindingRequest } from '../api/bindingsTypes';
import type { PermitTypeTable } from '../api/types';

/*
 * Model of binding a sheet table to a permit-type table (Permits, PM-11): pure wizard logic, no React.
 * The checks mirror the server ones (`PermitBindingValidator`), but are ALWAYS only a hint: the last word is `422`.
 */

export const BindingModes = ['Rows', 'Formulas'] as const;
export type BindingMode = (typeof BindingModes)[number];

/** The "rows from permit" mode — the only one in which a document has something to update (DocumentTableDto.permitBinding.mode). */
export const RowsMode: BindingMode = 'Rows';

export const SelectionRules = ['ByFacilityPeriodEnd', 'FromHeaderLookup'] as const;
export type SelectionRule = (typeof SelectionRules)[number];

export const BindingRoles = ['RowKey', 'Limit', 'Info'] as const;
export type BindingRole = (typeof BindingRoles)[number];

// Roles of binding COLUMNS (not RBAC roles; the server equivalent is PermitColumnRole): named constants, not
// a comparison with a string literal, which the PrincipleTests guard takes for the client's own RBAC.
const RowKeyRole: BindingRole = 'RowKey';
const LimitRole: BindingRole = 'Limit';

/** Role of a permit column in the mapping; `None` — the column is not used. */
export type MappingRole = BindingRole | 'None';

/** One permit table column in the mapping. */
export interface MappingRow {
  readonly fieldCode: string;
  readonly role: MappingRole;
  /** Sheet column (`TemplateColumnDto.id`); `null` until chosen. */
  readonly sheetColumnId: number | null;
}

/** Wizard draft. */
export interface BindingDraft {
  readonly permitTypeCode: string;
  readonly permitTableCode: string;
  readonly mode: BindingMode;
  readonly selectionRule: SelectionRule;
  readonly headerFieldDefId: number | null;
  readonly mapping: readonly MappingRow[];
}

/** Sheet column as the version structure returns it (needed for the mapping). */
export interface SheetColumnRef {
  readonly id: number;
  readonly code: string;
  readonly isReadOnly: boolean;
  readonly name: string;
}

/** Sheet table being bound to. */
export interface SheetTableRef {
  readonly id: number;
  readonly code: string;
  /** `Fixed` | `Dynamic` | `Mixed` (structure row mode). */
  readonly rowMode: string;
  readonly columns: readonly SheetColumnRef[];
}

/** Version structure table → reference for the mapping (column names in the user's language, otherwise the code). */
export function sheetRefOf(table: TemplateTable): SheetTableRef {
  return {
    id: table.id,
    code: table.code,
    rowMode: table.rowMode,
    columns: table.columns.map((column) => ({
      id: column.id,
      code: column.code,
      isReadOnly: column.isReadOnly,
      name: localized(column.headerL10n) || column.code,
    })),
  };
}

/** Codes by which a permit column is suggested as "Limit" (mockup: `LIMIT_CODES` + the word "limit"). */
const LimitCodes: readonly string[] = ['Emission_t_year', 'Permitted_t_year', 'Annual', 'Permissible_mg_dm3'];

export const emptyDraft = (): BindingDraft => ({
  permitTypeCode: '',
  permitTableCode: '',
  mode: 'Rows',
  selectionRule: 'ByFacilityPeriodEnd',
  headerFieldDefId: null,
  mapping: [],
});

/** Binding code: unique in the system, so taken from the version table `Id` and its code. */
export function bindingCodeFor(table: { readonly id: number; readonly code: string }): string {
  return `PB${String(table.id)}_${table.code}`.slice(0, 64);
}

const sameCode = (a: string, b: string): boolean => a.toLowerCase() === b.toLowerCase();

/**
 * Suggested column layout (mockup, `defaultMap`): row keys → `RowKey`, a known limit column → `Limit`,
 * other code matches → `Info`; without a code match the column stays unused.
 */
export function suggestMapping(permitTable: PermitTypeTable, sheet: SheetTableRef): MappingRow[] {
  const used = new Set<number>();

  return [...permitTable.columns]
    .filter((column) => column.isRetired !== true)
    .sort((a, b) => a.order - b.order)
    .map((column) => {
      const match = sheet.columns.find((candidate) => !used.has(candidate.id) && candidate.isReadOnly && sameCode(candidate.code, column.code));
      if (match === undefined) return { fieldCode: column.code, role: 'None' as const, sheetColumnId: null };

      used.add(match.id);
      const role: BindingRole = column.key
        ? 'RowKey'
        : LimitCodes.some((code) => sameCode(code, column.code)) || /limit/i.test(column.code)
          ? 'Limit'
          : 'Info';

      return { fieldCode: column.code, role, sheetColumnId: match.id };
    });
}

/**
 * Layout for the "Columns" step: empty — the suggestion (`suggestMapping`); otherwise (editing an existing binding) —
 * existing rows stay, and permit columns that were not there are added as unused, in table order.
 */
export function completeMapping(permitTable: PermitTypeTable, current: readonly MappingRow[], sheet: SheetTableRef): MappingRow[] {
  if (current.length === 0) return suggestMapping(permitTable, sheet);

  const byField = new Map(current.map((row) => [row.fieldCode, row] as const));

  return [...permitTable.columns]
    .filter((column) => column.isRetired !== true)
    .sort((a, b) => a.order - b.order)
    .map((column) => byField.get(column.code) ?? { fieldCode: column.code, role: 'None' as const, sheetColumnId: null });
}

/** What is wrong with the mapping; `null` — fine. `fieldCode`/`columnCode` — for the label. */
export type MappingProblem =
  | { readonly kind: 'noColumn'; readonly fieldCode: string }
  | { readonly kind: 'duplicateColumn'; readonly columnCode: string }
  | { readonly kind: 'notReadOnly'; readonly columnCode: string }
  | { readonly kind: 'noRowKey' }
  | { readonly kind: 'manyLimits' };

/** Validation of a `Rows`-mode mapping (mirror of `bindingNoRowKey`, `bindingManyLimits`, `bindingNotReadOnly`…). */
export function mappingProblem(draft: BindingDraft, sheet: SheetTableRef): MappingProblem | null {
  if (draft.mode !== 'Rows') return null;

  const used = draft.mapping.filter((row) => row.role !== 'None');
  const seen = new Set<number>();
  for (const row of used) {
    const column = sheet.columns.find((candidate) => candidate.id === row.sheetColumnId);
    if (column === undefined) return { kind: 'noColumn', fieldCode: row.fieldCode };
    if (seen.has(column.id)) return { kind: 'duplicateColumn', columnCode: column.code };
    seen.add(column.id);
    if (!column.isReadOnly) return { kind: 'notReadOnly', columnCode: column.code };
  }

  if (!used.some((row) => row.role === RowKeyRole)) return { kind: 'noRowKey' };
  if (used.filter((row) => row.role === LimitRole).length > 1) return { kind: 'manyLimits' };

  return null;
}

/** What is wrong with the table and rule choice; `null` — fine. */
export type DraftProblem = 'typeRequired' | 'tableRequired' | 'headerFieldRequired' | 'rowsNeedDynamic';

export function draftProblem(draft: BindingDraft, sheet: SheetTableRef): DraftProblem | null {
  if (draft.permitTypeCode.length === 0) return 'typeRequired';
  if (draft.permitTableCode.length === 0) return 'tableRequired';
  if (draft.selectionRule === 'FromHeaderLookup' && draft.headerFieldDefId === null) return 'headerFieldRequired';
  // Mirror of `bindingRowsNeedDynamic`: rows from a permit — only in `Dynamic`/`Mixed`.
  if (draft.mode === 'Rows' && sheet.rowMode === 'Fixed') return 'rowsNeedDynamic';

  return null;
}

/** `PUT` body: in `Formulas` mode there are no columns, the header field — only for `FromHeaderLookup`. */
export function toRequest(draft: BindingDraft, sheet: SheetTableRef): SavePermitBindingRequest {
  const columns =
    draft.mode === 'Formulas'
      ? []
      : draft.mapping
          .filter((row): row is MappingRow & { role: BindingRole; sheetColumnId: number } => row.role !== 'None' && row.sheetColumnId !== null)
          .map((row) => ({ permitFieldCode: row.fieldCode, role: row.role, sheetColumnDefId: row.sheetColumnId }));

  return {
    permitTypeCode: draft.permitTypeCode,
    permitTableCode: draft.permitTableCode,
    sheetTableDefId: sheet.id,
    mode: draft.mode,
    selectionRule: draft.selectionRule,
    headerFieldDefId: draft.selectionRule === 'FromHeaderLookup' ? draft.headerFieldDefId : null,
    isActive: true,
    columns,
  };
}

const isRole = (value: string): value is BindingRole => (BindingRoles as readonly string[]).includes(value);

/** Draft from an existing binding (edit). An unknown role from the server becomes `Info`. */
export function draftOfBinding(binding: PermitBinding, permitTable: PermitTypeTable | undefined): BindingDraft {
  const byField = new Map(binding.columns.map((column) => [column.permitFieldCode, column] as const));
  const fields = permitTable === undefined ? binding.columns.map((column) => column.permitFieldCode) : [...permitTable.columns].sort((a, b) => a.order - b.order).map((column) => column.code);

  return {
    permitTypeCode: binding.permitTypeCode,
    permitTableCode: binding.permitTableCode,
    mode: binding.mode === 'Formulas' ? 'Formulas' : 'Rows',
    selectionRule: binding.selectionRule === 'FromHeaderLookup' ? 'FromHeaderLookup' : 'ByFacilityPeriodEnd',
    headerFieldDefId: binding.headerFieldDefId,
    mapping: fields.map((fieldCode) => {
      const column = byField.get(fieldCode);

      return column === undefined
        ? { fieldCode, role: 'None' as const, sheetColumnId: null }
        : { fieldCode, role: isRole(column.role) ? column.role : ('Info' as const), sheetColumnId: column.sheetColumnDefId };
    }),
  };
}

/** Reason for "no permit": the server `reasonIfNone`; an unknown one becomes `other`. */
export type NoPermitReason = 'noFacility' | 'noPermit' | 'headerEmpty' | 'headerUnknown' | 'other';

export function reasonKind(reason: string | null): NoPermitReason {
  return reason === 'noFacility' || reason === 'noPermit' || reason === 'headerEmpty' || reason === 'headerUnknown' ? reason : 'other';
}

/** Known cases of view and update warnings; an unknown one becomes `other`. */
export type WarningKind =
  | 'inactive'
  | 'formulasMode'
  | 'notRowsBinding'
  | 'documentOtherVersion'
  | 'tableUnavailable'
  | 'fieldUnreadable'
  | 'notValidAtPeriodEnd'
  | 'rowCountUnknown'
  | 'rowsClamped'
  | 'planFailed'
  | 'valueSkipped'
  | 'rowDeleted'
  | 'cellNotFromPermit'
  | 'approvedMonths'
  | 'firstMonthHeld'
  | 'sheetLocked'
  | 'periodUnknown'
  | 'periodClosed'
  | 'other';

/** Warning case by the tail of its code (`binding.warning.inactive` → `inactive`). */
export function warningKind(warning: PermitPreviewWarning): WarningKind {
  const tail = warning.code.slice(warning.code.lastIndexOf('.') + 1);
  switch (tail) {
    case 'inactive':
    case 'formulasMode':
    case 'notRowsBinding':
    case 'documentOtherVersion':
    case 'tableUnavailable':
    case 'fieldUnreadable':
    case 'rowCountUnknown':
    case 'rowsClamped':
    case 'planFailed':
    case 'valueSkipped':
    case 'rowDeleted':
    case 'cellNotFromPermit':
    case 'approvedMonths':
    case 'firstMonthHeld':
    case 'sheetLocked':
    case 'periodUnknown':
    // CL-30: `PermitBindingService` returns `binding.warning.periodClosed`; without this case - "other".
    case 'periodClosed':
      return tail;
    case 'permitNotValidAtPeriodEnd':
      return 'notValidAtPeriodEnd';
    case 'noPermit':
      return 'planFailed';
    default:
      return 'other';
  }
}
/** Summary of "Update from permit" for display: numbers and keys, no text. */
export interface RefreshSummary {
  readonly added: number;
  readonly updated: number;
  readonly keptKeys: readonly string[];
  readonly warnings: readonly PermitPreviewWarning[];
  /** Nothing changed and nothing is left "outside the permit". */
  readonly unchanged: boolean;
}

export function refreshSummary(result: PermitRefreshResult): RefreshSummary {
  return {
    added: result.added,
    updated: result.updated,
    keptKeys: result.removedFromPermit,
    warnings: result.warnings,
    unchanged: result.added === 0 && result.updated === 0 && result.removedFromPermit.length === 0,
  };
}
