import type { TemplateStructureDto } from '@/api/types';
import { localized } from '@/shared/i18n/localized';
import type { ScriptCompletionBase } from './ScriptEditor';
import type { ScriptFunctionInfo, ScriptInputColumn, ScriptInputTable } from './scriptCompletion';
import type { ScriptOutlineDto, ScriptTableDto } from './types';
import type { ScriptCatalogueEntry } from './scriptCatalogue';
import type { SourceTemplateOption } from '../expressions/sourceArguments';

/**
 * Assembling the editor completion context from the responses of existing APIs (template
 * version structure, expression metadata). Pure functions.
 */

export interface ScriptTemplateSource {
  readonly templateCode: string;
  readonly structure: Pick<TemplateStructureDto, 'sheets'>;
}

interface TemplateRef {
  readonly id: number;
  readonly code: string;
  readonly isArchived: boolean;
}

interface VersionRef {
  readonly id: number;
  readonly status: string;
}

/** Template codes named in the script (`Template.Table`). */
export function namedTemplateCodes(outline: ScriptOutlineDto | null): string[] {
  const codes = new Set<string>();
  for (const table of outline?.tables ?? []) {
    if (table.templateCode !== null && table.templateCode !== '') codes.add(table.templateCode);
  }
  return [...codes];
}

/**
 * Which templates to read the structure of. If the script named a template, only that one; otherwise all
 * non-archived ones (there is no "columns by table code" API, so the table code is searched
 * in current versions).
 */
export function templatesToRead<T extends TemplateRef>(
  outline: ScriptOutlineDto | null,
  templates: readonly T[],
): T[] {
  if ((outline?.tables.length ?? 0) === 0) return [];

  const live = templates.filter((template) => !template.isArchived);
  const named = namedTemplateCodes(outline);
  if (named.length === 0) return live;

  const picked = live.filter((template) => named.includes(template.code));
  return picked.length === 0 ? live : picked;
}

/** Current template version: the published one with the largest Id; `null` means none is published. */
export function liveTemplateVersionId(versions: readonly VersionRef[]): number | null {
  let best: number | null = null;
  for (const version of versions) {
    if (version.status !== 'Published') continue;
    if (best === null || version.id > best) best = version.id;
  }
  return best;
}

/** Maximum number of codes in a `script/tables` request (the same on the server). */
export const MaxScriptTableCodes = 50;

/** Script table codes for `script/tables`: `Template.Table` if a template is named, otherwise `Table`; without duplicates. */
export function scriptTableCodes(outline: ScriptOutlineDto | null): string[] {
  const codes = new Set<string>();
  for (const table of outline?.tables ?? []) {
    codes.add(
      table.templateCode !== null && table.templateCode !== ''
        ? `${table.templateCode}.${table.code}`
        : table.code,
    );
  }
  return [...codes].slice(0, MaxScriptTableCodes);
}

/**
 * `script/tables` response → completion tables. The server returns an entry for every template that has the table code (`Requested` without
 * a template matches several): columns and month aliases are MERGED by table code, since a script without a template
 * (`rows from T`) reads any of them. Columns with the same code are merged (monthly if it is so in at least one).
 */
export function inputTablesFromDtos(tables: readonly ScriptTableDto[]): ScriptInputTable[] {
  const byCode = new Map<
    string,
    { columns: Map<string, ScriptInputColumn>; aliases: Set<string> }
  >();
  for (const table of tables) {
    let entry = byCode.get(table.tableCode);
    if (entry === undefined) {
      entry = { columns: new Map(), aliases: new Set() };
      byCode.set(table.tableCode, entry);
    }
    for (const column of table.columns) {
      const known = entry.columns.get(column.code);
      entry.columns.set(column.code, {
        code: column.code,
        header: null,
        dataType: known?.dataType ?? column.dataType,
        isMonthColumn: (known?.isMonthColumn ?? false) || column.isMonthColumn,
        monthNumber: known?.monthNumber ?? column.monthNumber,
        monthName: known?.monthName ?? column.monthName,
        // Two templates may have the column in different units: then none is told.
        unitCode: known === undefined || known.unitCode === column.unitCode ? column.unitCode : null,
      });
    }
    for (const alias of table.monthAliases) entry.aliases.add(alias);
  }
  return [...byCode].map(([tableCode, entry]) => ({
    tableCode,
    columns: [...entry.columns.values()],
    monthAliases: [...entry.aliases],
  }));
}

/** Tables from the outline → their columns from template structures. */
export function inputTablesFor(
  outline: ScriptOutlineDto | null,
  sources: readonly ScriptTemplateSource[],
): ScriptInputTable[] {
  const result: ScriptInputTable[] = [];
  const seen = new Set<string>();

  for (const table of outline?.tables ?? []) {
    if (seen.has(table.code)) continue;

    const candidates =
      table.templateCode === null || table.templateCode === ''
        ? sources
        : sources.filter((source) => source.templateCode === table.templateCode);

    for (const source of candidates) {
      const found = source.structure.sheets
        .flatMap((sheet) => sheet.tables)
        .find((candidate) => candidate.code === table.code);
      if (found === undefined) continue;

      seen.add(table.code);
      result.push({
        tableCode: table.code,
        columns: found.columns.map((column) => ({
          code: column.code,
          header: localized(column.headerL10n),
          dataType: column.dataType,
          isMonthColumn: column.isMonthColumn ?? false,
          monthNumber: column.monthNumber ?? null,
        })),
      });
      break;
    }
  }

  return result;
}

export interface MetadataFunction {
  readonly name: string;
  readonly resultType: string | null;
  readonly minArgs: number;
  readonly maxArgs: number | null;
}

/** Function signature for completion: `Name(1…) → Number`. */
export function functionInfo(fn: MetadataFunction): ScriptFunctionInfo {
  let arity: string;
  if (fn.maxArgs === null) arity = `${String(fn.minArgs)}…`;
  else if (fn.maxArgs === fn.minArgs) arity = String(fn.minArgs);
  else arity = `${String(fn.minArgs)}…${String(fn.maxArgs)}`;
  const result = fn.resultType === null ? '' : ` → ${fn.resultType}`;

  return { name: fn.name, signature: `${fn.name}(${arity})${result}` };
}

/** Everything that does not depend on the cursor, for the completion provider. */
export function assembleCompletionBase(parts: {
  readonly outline: ScriptOutlineDto | null;
  readonly sources: readonly ScriptTemplateSource[];
  readonly functions: readonly MetadataFunction[];
  /** Tables from `script/tables`; empty or `undefined` means the fallback path from template structures. */
  readonly liveTables?: readonly ScriptInputTable[];
  /** ✎ hse400-direct-ref P1 (AC-5): `DOCVALUE` source templates from expression metadata. */
  readonly sourceTemplates?: readonly SourceTemplateOption[];
  /** F400: what the system has. */
  readonly catalogue?: readonly ScriptCatalogueEntry[];
  readonly describe?: ScriptCompletionBase['describe'];
}): ScriptCompletionBase {
  return {
    outline: parts.outline,
    tables:
      parts.liveTables !== undefined && parts.liveTables.length > 0
        ? parts.liveTables
        : inputTablesFor(parts.outline, parts.sources),
    functions: parts.functions.map(functionInfo),
    sourceTemplates: parts.sourceTemplates ?? [],
    catalogue: parts.catalogue ?? [],
    describe: parts.describe,
  };
}
