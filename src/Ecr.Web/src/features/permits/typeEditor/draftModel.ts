import type { PermitType, PermitTypeColumn, PermitTypeRule, PermitTypeTable } from '../api/types';
import { ListScopes, isValidCode, type ColumnDataType, type ListScopeKey, type TypeDraft } from './draftTypes';

/*
 * Working copy of a permit type definition (Permits, PM-08b). PURE model: no React and no network.
 *
 * The working copy is the same fields that go into `PUT /api/v1/permit-types/{code}` (name, category,
 * checks, tables, header fields).
 *
 * ⛔ All functions are immutable: they return a NEW copy (or the same one if there is nothing to change). Dialogs
 * (PM-08c) call them via `useTypeEditor().apply(...)` and depend ONLY on the signatures of this file.
 *
 * Invariants held by every write function (also checked by tests with mutation proof):
 *  - the key column is always required (`normalizeColumn`);
 *  - table code and column code within the parent are unique case-insensitively (as on the server);
 *  - `order` — position in the array, without gaps (`renumber`);
 *  - list settings match the scope (`withListScope`), precision — only for Decimal.
 */

/** Programmer error: a write function was called with something the validator should have stopped earlier. */
export class DraftModelError extends Error {
  constructor(
    readonly reason: 'tableExists' | 'tableMissing' | 'columnExists' | 'columnMissing' | 'codeInvalid',
    message: string,
  ) {
    super(message);
    this.name = 'DraftModelError';
  }
}

/** Working copy from the server response. */
export function draftOf(type: Pick<PermitType, 'nameL10n' | 'category' | 'rules' | 'tables' | 'headerFields'>): TypeDraft {
  return {
    nameL10n: type.nameL10n,
    category: type.category,
    rules: type.rules,
    tables: type.tables.map((table) => ({ ...table, columns: table.columns.map(normalizeColumn) })),
    headerFields: type.headerFields.map(normalizeColumn),
  };
}

const sameCode = (a: string, b: string): boolean => a.toLowerCase() === b.toLowerCase();

/** Table by code. */
export function findTable(draft: TypeDraft, tableCode: string): PermitTypeTable | undefined {
  return draft.tables.find((table) => sameCode(table.code, tableCode));
}

/** Column by code. */
export function findColumn(table: PermitTypeTable, columnCode: string): PermitTypeColumn | undefined {
  return table.columns.find((column) => sameCode(column.code, columnCode));
}

/**
 * Brings a column to the form allowed by the server: key ⇒ required; precision — only in
 * Decimal; list settings — only in Lookup and only those belonging to the scope.
 */
export function normalizeColumn(column: PermitTypeColumn): PermitTypeColumn {
  const lookup = column.dataType === 'Lookup';
  const scope = lookup ? column.listScope : null;
  const decimal = column.dataType === 'Decimal';

  return {
    ...column,
    required: column.key ? true : column.required,
    unitId: column.dataType === 'Int' || decimal ? column.unitId : null,
    group: column.group === null || column.group === '' ? null : column.group,
    precision: decimal ? column.precision : null,
    scale: decimal && column.precision !== null ? column.scale : null,
    listScope: scope,
    listRegistryCode: scope === ListScopes.shared ? column.listRegistryCode : null,
    siblingTableCode: scope === ListScopes.permit ? column.siblingTableCode : null,
    choices: scope === ListScopes.type ? column.choices : null,
  };
}

function renumberColumns(columns: readonly PermitTypeColumn[]): PermitTypeColumn[] {
  return columns.map((column, index) => ({ ...normalizeColumn(column), order: index + 1 }));
}

function renumberTables(tables: readonly PermitTypeTable[]): PermitTypeTable[] {
  return tables.map((table, index) => ({ ...table, order: index + 1 }));
}

function mapTable(
  draft: TypeDraft,
  tableCode: string,
  change: (table: PermitTypeTable) => PermitTypeTable,
): TypeDraft {
  if (findTable(draft, tableCode) === undefined) {
    throw new DraftModelError('tableMissing', `Таблиці «${tableCode}» немає в чернетці.`);
  }
  return {
    ...draft,
    tables: draft.tables.map((table) => (sameCode(table.code, tableCode) ? change(table) : table)),
  };
}

/** Replaces the header fields; `order` follows the position. */
export function withHeaderFields(draft: TypeDraft, fields: readonly PermitTypeColumn[]): TypeDraft {
  return { ...draft, headerFields: renumberColumns(fields) };
}

/** Appends a header field. Code taken or invalid — `DraftModelError`. */
export function addHeaderField(draft: TypeDraft, field: PermitTypeColumn): TypeDraft {
  if (!isValidCode(field.code)) throw new DraftModelError('codeInvalid', `Header field code ${field.code} is not allowed.`);
  if (draft.headerFields.some((column) => sameCode(column.code, field.code))) {
    throw new DraftModelError('columnExists', `The header already has a field ${field.code}.`);
  }
  return withHeaderFields(draft, [...draft.headerFields, field]);
}

/** Deletes a header field with its role. */
export function removeHeaderField(draft: TypeDraft, code: string): TypeDraft {
  return withHeaderFields(draft, draft.headerFields.filter((column) => !sameCode(column.code, code)));
}

/** Template of a new table (the "Add table…" wizard). */
export interface NewTable {
  readonly code: string;
  readonly nameL10n: Readonly<Record<string, string>>;
  readonly columns: readonly PermitTypeColumn[];
}

/** Appends a table to the end. Code taken or invalid — `DraftModelError`. */
export function addTable(draft: TypeDraft, table: NewTable): TypeDraft {
  if (!isValidCode(table.code)) {
    throw new DraftModelError('codeInvalid', `Код таблиці «${table.code}» недопустимий.`);
  }
  if (findTable(draft, table.code) !== undefined) {
    throw new DraftModelError('tableExists', `Таблиця «${table.code}» уже є.`);
  }
  const added: PermitTypeTable = {
    code: table.code,
    nameL10n: table.nameL10n,
    order: draft.tables.length + 1,
    columns: renumberColumns(table.columns),
    rules: [],
  };
  return { ...draft, tables: renumberTables([...draft.tables, added]) };
}

/** Deletes a table together with its columns and checks. No such table — `DraftModelError`. */
export function removeTable(draft: TypeDraft, tableCode: string): TypeDraft {
  mapTable(draft, tableCode, (table) => table);
  return { ...draft, tables: renumberTables(draft.tables.filter((table) => !sameCode(table.code, tableCode))) };
}

/** Changes the table name (the code does not change). */
export function renameTable(draft: TypeDraft, tableCode: string, nameL10n: Readonly<Record<string, string>>): TypeDraft {
  return mapTable(draft, tableCode, (table) => ({ ...table, nameL10n }));
}

/** Appends one column to the end of the table. */
export function addColumn(draft: TypeDraft, tableCode: string, column: PermitTypeColumn): TypeDraft {
  return appendColumns(draft, tableCode, [column]);
}

/** Appends several columns to the end of the table in one step ("Add months January–December…"). */
export function appendColumns(draft: TypeDraft, tableCode: string, columns: readonly PermitTypeColumn[]): TypeDraft {
  return mapTable(draft, tableCode, (table) => {
    const taken = new Set(table.columns.map((column) => column.code.toLowerCase()));
    for (const column of columns) {
      if (!isValidCode(column.code)) {
        throw new DraftModelError('codeInvalid', `Код стовпця «${column.code}» недопустимий.`);
      }
      if (taken.has(column.code.toLowerCase())) {
        throw new DraftModelError('columnExists', `Стовпець «${column.code}» уже є в «${table.code}».`);
      }
      taken.add(column.code.toLowerCase());
    }
    return { ...table, columns: renumberColumns([...table.columns, ...columns]) };
  });
}

/** Adds a check: `tableCode === null` — to the type header, otherwise to a table. No such table — `DraftModelError`. */
export function addRule(draft: TypeDraft, rule: PermitTypeRule, tableCode: string | null): TypeDraft {
  if (tableCode === null) return { ...draft, rules: [...draft.rules, rule] };
  return mapTable(draft, tableCode, (table) => ({ ...table, rules: [...table.rules, rule] }));
}

/** Changes column fields. The code does not change (after publication it is immutable). */
export function updateColumn(
  draft: TypeDraft,
  tableCode: string,
  columnCode: string,
  patch: Partial<Omit<PermitTypeColumn, 'code' | 'order'>>,
): TypeDraft {
  return mapTable(draft, tableCode, (table) => {
    if (findColumn(table, columnCode) === undefined) {
      throw new DraftModelError('columnMissing', `Стовпця «${columnCode}» немає в «${tableCode}».`);
    }
    return {
      ...table,
      columns: table.columns.map((column) =>
        sameCode(column.code, columnCode)
          ? normalizeColumn({ ...column, ...patch, code: column.code, order: column.order })
          : column,
      ),
    };
  });
}

/** Deletes a column. */
export function removeColumn(draft: TypeDraft, tableCode: string, columnCode: string): TypeDraft {
  return mapTable(draft, tableCode, (table) => {
    if (findColumn(table, columnCode) === undefined) {
      throw new DraftModelError('columnMissing', `Стовпця «${columnCode}» немає в «${tableCode}».`);
    }
    return { ...table, columns: renumberColumns(table.columns.filter((column) => !sameCode(column.code, columnCode))) };
  });
}

/** Moves a column to position `toIndex` (zero-based, clamped to the array bounds). */
export function moveColumn(draft: TypeDraft, tableCode: string, columnCode: string, toIndex: number): TypeDraft {
  return mapTable(draft, tableCode, (table) => {
    const from = table.columns.findIndex((column) => sameCode(column.code, columnCode));
    if (from < 0) throw new DraftModelError('columnMissing', `Стовпця «${columnCode}» немає в «${tableCode}».`);
    const target = Math.max(0, Math.min(table.columns.length - 1, toIndex));
    const next = [...table.columns];
    const [moved] = next.splice(from, 1);
    next.splice(target, 0, moved!);
    return { ...table, columns: renumberColumns(next) };
  });
}

/** New list scope: clears the fields that do not belong to it and sets the defaults. */
export function withListScope(
  column: PermitTypeColumn,
  scope: ListScopeKey,
  siblingTables: readonly string[] = [],
): PermitTypeColumn {
  const base = { ...column, dataType: 'Lookup', listScope: ListScopes[scope] };
  switch (scope) {
    case 'shared':
      return normalizeColumn({ ...base, listRegistryCode: column.listRegistryCode, siblingTableCode: null, choices: null });
    case 'type':
      return normalizeColumn({ ...base, listRegistryCode: null, siblingTableCode: null, choices: column.choices ?? [] });
    case 'permit':
      return normalizeColumn({
        ...base,
        listRegistryCode: null,
        siblingTableCode: column.siblingTableCode ?? siblingTables[0] ?? null,
        choices: null,
      });
  }
}

/** List scope of a column or `null` if it is not a reference. */
export function scopeKeyOf(column: Pick<PermitTypeColumn, 'dataType' | 'listScope'>): ListScopeKey | null {
  if (column.dataType !== 'Lookup') return null;
  const found = (Object.keys(ListScopes) as ListScopeKey[]).find((key) => ListScopes[key] === column.listScope);
  return found ?? null;
}

/** Columns of other tables that take values from this one (for the table delete dialog). */
export function referencesTo(draft: TypeDraft, tableCode: string): { tableCode: string; columnCode: string }[] {
  return draft.tables.flatMap((table) =>
    table.columns
      .filter((column) => column.siblingTableCode !== null && sameCode(column.siblingTableCode, tableCode))
      .map((column) => ({ tableCode: table.code, columnCode: column.code })),
  );
}

/** Key columns of the table in display order. */
export function keyColumns(table: PermitTypeTable): PermitTypeColumn[] {
  return table.columns.filter((column) => column.key);
}

/**
 * Names of key columns for the hint "Unique rows: Permit + A + B". An empty array — no key
 * yet. The name is already chosen in the sample's language (`labelOf`).
 */
export function uniqueKeyParts(table: PermitTypeTable, labelOf: (column: PermitTypeColumn) => string): string[] {
  return keyColumns(table).map(labelOf);
}

/** Free code: `base`, then `base_2`, `base_3`… Invalid characters become underscores. */
export function freeCode(base: string, taken: Iterable<string>): string {
  const used = new Set([...taken].map((code) => code.toLowerCase()));
  let stem = base.replace(/[^A-Za-z0-9]+/g, '_').replace(/^_+|_+$/g, '');
  if (stem === '') stem = 'Item';
  if (!/^[A-Za-z]/.test(stem)) stem = `C_${stem}`;
  stem = stem.slice(0, 60);
  if (!used.has(stem.toLowerCase())) return stem;
  for (let n = 2; ; n += 1) {
    const candidate = `${stem}_${n}`;
    if (!used.has(candidate.toLowerCase())) return candidate;
  }
}

/** Default column for a new table and the "Add column" dialog. */
export function newColumn(code: string, nameL10n: Readonly<Record<string, string>>, dataType: ColumnDataType = 'String'): PermitTypeColumn {
  return normalizeColumn({
    code,
    nameL10n,
    dataType,
    unitId: null,
    required: false,
    key: false,
    group: null,
    precision: null,
    scale: null,
    listScope: dataType === 'Lookup' ? ListScopes.shared : null,
    listRegistryCode: null,
    siblingTableCode: null,
    choices: null,
    order: 0,
  });
}

export { ColumnDataTypes, ListScopes, ReservedColumnCode, isValidCode } from './draftTypes';
export type { ColumnDataType, ListScopeKey, TypeDraft } from './draftTypes';
export { countChanges, sameDraft } from './draftDiff';
export { validateDraft, validateForPublish } from './draftValidate';
export type { DraftProblem } from './draftValidate';
