import type { TemplateColumnDto, TemplateStructureDto } from '@/api/types';
import { draftOfFormula, emptyFormulaDraft, type FormulaDraft } from '@/features/templates/formula';

/** A sheet, table and row of the version structure — as `GET …/structure` returns them. */
export type TemplateSheet = TemplateStructureDto['sheets'][number];
export type TemplateTable = TemplateSheet['tables'][number];
export type TemplateRow = TemplateTable['rows'][number];

/**
 * The formula draft for a column or a row.
 *
 * ⛔ A 2026-09-23 defect: earlier `emptyFormulaDraft` was always here — reopening
 * on a column (row) with a saved formula showed an empty
 * editor, although PUT stored the expression (the structure now carries it — `GET …/structure`).
 */
export function columnFormulaDraft(tableId: number, column: TemplateColumnDto): FormulaDraft {
  return column.formulaExpression !== null
    ? draftOfFormula(tableId, 'Column', String(column.id), {
        dialect: column.formulaDialect ?? 'Template',
        expression: column.formulaExpression,
      })
    : emptyFormulaDraft(tableId, 'Column', String(column.id));
}

export function rowFormulaDraft(tableId: number, row: TemplateRow): FormulaDraft {
  return row.formulaExpression !== null
    ? draftOfFormula(tableId, 'Row', row.rowKey, {
        dialect: row.formulaDialect ?? 'Template',
        expression: row.formulaExpression,
      })
    : emptyFormulaDraft(tableId, 'Row', row.rowKey);
}

/**
 * What is chosen in the constructor tree (`UI-36`, mockup `screens-templates.js`: `?node=`).
 *
 * ⚠ An address, not a component state: a link to a table opens right on
 * it, the browser "Back" returns to the previous node. `UnsavedGuard` blocks only
 * a path change, so switching nodes (the search string) does not affect it.
 */
export type CtorNode =
  | { readonly kind: 'root' }
  | { readonly kind: 'sheet'; readonly code: string }
  | { readonly kind: 'table'; readonly id: number };

// ✎ D-603 step 8: `pi` — bindings of monthly column cells to PI (the tab is visible only with the integration right).
export const CtorTabs = ['columns', 'rows', 'formulas', 'rules', 'preview', 'permit', 'pi'] as const;
export type CtorTab = (typeof CtorTabs)[number];

export function nodeParam(node: CtorNode): string {
  switch (node.kind) {
    case 'root':
      return 'root';
    case 'sheet':
      return `s:${node.code}`;
    case 'table':
      return `t:${String(node.id)}`;
  }
}

export function sortedSheets(structure: TemplateStructureDto): TemplateSheet[] {
  return [...structure.sheets].sort((a, b) => a.ordinal - b.ordinal);
}

export function sortedTables(sheet: TemplateSheet): TemplateTable[] {
  return [...sheet.tables].sort((a, b) => a.ordinal - b.ordinal);
}

/** The found table together with the sheet and the "sheet.table" number (as in the mockup: `1.3`). */
export interface LocatedTable {
  readonly sheet: TemplateSheet;
  readonly sheetNo: number;
  readonly table: TemplateTable;
  readonly no: string;
}

export function locateTable(structure: TemplateStructureDto, id: number): LocatedTable | undefined {
  const sheets = sortedSheets(structure);
  for (let s = 0; s < sheets.length; s++) {
    const sheet = sheets[s]!;
    const tables = sortedTables(sheet);
    const index = tables.findIndex((table) => table.id === id);
    if (index >= 0) return { sheet, sheetNo: s + 1, table: tables[index]!, no: `${String(s + 1)}.${String(index + 1)}` };
  }

  return undefined;
}

/**
 * A node from the address. Unknown or vanished (the table was just deleted) — the default
 * node: the first table of the first sheet, as in the mockup; no tables —
 * the version root. An empty page in place of a vanished node would be a dead end.
 */
export function parseNode(raw: string | null, structure: TemplateStructureDto): CtorNode {
  if (raw === 'root') return { kind: 'root' };

  if (raw?.startsWith('s:') === true) {
    const code = raw.slice(2);
    if (structure.sheets.some((sheet) => sheet.code === code)) return { kind: 'sheet', code };
  }

  if (raw?.startsWith('t:') === true) {
    const id = Number(raw.slice(2));
    if (Number.isInteger(id) && locateTable(structure, id) !== undefined) return { kind: 'table', id };
  }

  for (const sheet of sortedSheets(structure)) {
    const first = sortedTables(sheet)[0];
    if (first !== undefined) return { kind: 'table', id: first.id };
  }

  return { kind: 'root' };
}

/** The table tab from the address; "Rows" of a dynamic table is legal — there is an explanation why there are no rows. */
export function parseTab(raw: string | null): CtorTab {
  return (CtorTabs as readonly string[]).includes(raw ?? '') ? (raw as CtorTab) : 'columns';
}

/**
 * The tree with the "Find a table" filter: a match by table name, code or number;
 * a match by SHEET name or code shows all its tables.
 */
export function filterTree(
  structure: TemplateStructureDto,
  query: string,
  nameOf: (table: TemplateTable) => string,
  sheetNameOf: (sheet: TemplateSheet) => string,
): { readonly sheet: TemplateSheet; readonly sheetNo: number; readonly tables: readonly { table: TemplateTable; no: string }[] }[] {
  const q = query.trim().toLowerCase();

  return sortedSheets(structure).flatMap((sheet, s) => {
    const tables = sortedTables(sheet).map((table, i) => ({ table, no: `${String(s + 1)}.${String(i + 1)}` }));
    if (q === '') return [{ sheet, sheetNo: s + 1, tables }];

    const sheetHit = sheetNameOf(sheet).toLowerCase().includes(q) || sheet.code.toLowerCase().includes(q);
    const hits = sheetHit
      ? tables
      : tables.filter(
          ({ table, no }) =>
            nameOf(table).toLowerCase().includes(q) || table.code.toLowerCase().includes(q) || no.startsWith(q),
        );

    return hits.length > 0 ? [{ sheet, sheetNo: s + 1, tables: hits }] : [];
  });
}

/** The formula target: a computed column or a table row (the "Formulas" tab). */
export type FormulaTarget =
  | { readonly kind: 'Column'; readonly column: TemplateColumnDto; readonly expression: string; readonly dialect: string }
  | { readonly kind: 'Row'; readonly row: TemplateRow; readonly expression: string; readonly dialect: string };

/**
 * Existing table formulas — only those the structure returned (`formulaExpression`).
 * ⚠ The mockup's "checked/error" state is not here: the structure does not carry it
 * (compilation — on write and publication); "Valid" must not be invented.
 */
export function formulasOf(table: TemplateTable): FormulaTarget[] {
  const columns = [...table.columns]
    .sort((a, b) => a.ordinal - b.ordinal)
    .flatMap((column): FormulaTarget[] =>
      column.formulaExpression === null
        ? []
        : [{ kind: 'Column', column, expression: column.formulaExpression, dialect: column.formulaDialect ?? 'Template' }],
    );
  const rows = [...table.rows]
    .sort((a, b) => a.ordinal - b.ordinal)
    .flatMap((row): FormulaTarget[] =>
      row.formulaExpression === null
        ? []
        : [{ kind: 'Row', row, expression: row.formulaExpression, dialect: row.formulaDialect ?? 'Template' }],
    );

  return [...columns, ...rows];
}

/** ✎ D-461: the formula of one table cell (the `Cell` scope) — for the "Allow manual value" switch. */
export interface CellFormulaTarget {
  readonly formula: NonNullable<TemplateTable['cellFormulas']>[number];
  readonly column: TemplateColumnDto | null;
  readonly row: TemplateRow | null;
}

/**
 * ✎ D-461: table cell formulas (`TableDto.cellFormulas`). The expression editor is not opened for them here
 * (`formulaApi` addresses only a column and a row) — only the manual value switch.
 */
export function cellFormulasOf(table: TemplateTable): CellFormulaTarget[] {
  const formulas = table.cellFormulas ?? [];
  if (formulas.length === 0) return [];

  const columns = new Map(table.columns.map((column) => [column.id, column]));
  const rows = new Map(table.rows.map((row) => [row.rowKey, row]));

  return formulas.map((formula) => ({
    formula,
    column: columns.get(formula.columnDefId) ?? null,
    row: rows.get(formula.rowKey) ?? null,
  }));
}
