import { serverMessage } from '@/features/registries/rc816/serverMessage';
import { saveBatch, type RegistryBatchItem } from '@/features/registries/rows/api';
import type { PermitCellValue } from '../lib/columns';
import { canonicalKey, type KeyPart, type KeyPartType } from '@/features/registries/keys/normalizeKey';
import { parseBlock } from '@/features/registries/rc812/rowModel';
import { MaxPastedRows, parsePastedLines } from '../lib/pasteRows';
import { isLookup, newRowItem, type PermitField, type PickerData, pickerOptions } from './model';

/*
 * Paste from Excel and file import into the permit table (PM-07).
 *
 * ⚠ There is no separate "batch" endpoint for permit rows: rows are written through the existing `entries/batch` of the table registry
 * (up to 2000 rows per call). Here the block is parsed by `parsePastedRows` (PM-06), matched with pickers, and sent
 * in chunks of {@link ImportChunk} rows. Each chunk is atomic (`applied: false` = nothing was written).
 *
 * ⛔ Decision 19.10: "all or nothing". Parse remarks, more than 5000 rows (`MaxPastedRows`), or a server refusal during
 * validation block the ENTIRE write; validation of all chunks goes BEFORE the first write. The only exception the client does not
 * control is a refusal of a middle chunk during the write because of a concurrent change by another user (a real race):
 * that is `stopped` and a known limit. Duplicate keys inside the file are caught by `planImport` before any write.
 */

/** Rows per `entries/batch` call (server limit — 2000). */
export const ImportChunk = 500;

export type ImportIssueReason =
  | 'number'
  | 'bool'
  | 'date'
  | 'limit'
  | 'integer'
  | 'unknownValue'
  | 'ambiguous'
  | 'notSource'
  | 'notDerived'
  | 'duplicateKey';

/** Reasons why a reference-column value did not become a record (`notDerived` - Region/Area not derived from the NAE source). */
export const LookupReasons: readonly ImportIssueReason[] = ['unknownValue', 'ambiguous', 'notSource', 'notDerived'];

/** A cell that could not be read: paste row (from 1), column, raw text. */
export interface ImportIssue {
  readonly row: number;
  readonly column: string;
  readonly text: string;
  readonly reason: ImportIssueReason;
}

/** Value of a reference column: a record (id, label) or the reason why not. */
export type LookupHit =
  | { readonly id: string; readonly label?: string }
  | { readonly reason: 'unknownValue' | 'ambiguous' | 'notSource' };

/** Region/Area cell derived from the NAE source: a record or a reason (`noScope`, `noMatch`, `ambiguous`). */
export type DerivedHit = { readonly id: string; readonly label: string } | { readonly reason: string };

/**
 * How the plan reads reference columns. `resolve` → `null`: the answer has not arrived yet (the plan is "being checked", not clean).
 * `derive(naeId)` → Region/Area cells of the source by column code.
 */
export interface LookupResolver {
  readonly resolve: (field: PermitField, text: string) => LookupHit | null;
  readonly derive?: (naeId: string) => ReadonlyMap<string, DerivedHit> | undefined;
  /** Columns derived from the NAE source when the file has them empty. */
  readonly derivable?: readonly string[];
  /** NAE columns (the source from which Region/Area are derived). */
  readonly naeColumns?: readonly string[];
}

/** A cell filled from the NAE source (marked "from NAE" in the preview). */
export interface DerivedMark {
  readonly row: number;
  readonly column: string;
  readonly label: string;
}

/** An optional cell that could not be derived: stays empty, does not block the write. */
export interface UnderivedMark {
  readonly row: number;
  readonly column: string;
  readonly reason: string;
}

export interface ImportRow {
  /** Paste row number (from 1, without empty ones). */
  readonly index: number;
  readonly item: RegistryBatchItem;
  /** The row was read without remarks. */
  readonly clean: boolean;
}

export interface ImportPlan {
  readonly rows: readonly ImportRow[];
  readonly issues: readonly ImportIssue[];
  /** Cells to the right of the last table column (discarded). */
  readonly extraCells: number;
  /** Region/Area cells filled from the NAE source. */
  readonly derived?: readonly DerivedMark[];
  /** Optional cells that could not be derived (stayed empty). */
  readonly underived?: readonly UnderivedMark[];
  /** Reference values are still being checked by the server. */
  readonly pending?: boolean;
}

function isoText(value: PermitCellValue): string {
  if (value === null || value === undefined) return '';
  return typeof value === 'boolean' ? (value ? 'true' : 'false') : String(value);
}

/**
 * Text block → batch of new rows. A row with an unrecognized cell (`number`, `bool`, `date`, a value that
 * is not in the list) is NOT silently added with an empty cell: it stays in the plan as "with a remark" and does not
 * go to the write until the text is fixed.
 */
export function planImport(
  text: string,
  fields: readonly PermitField[],
  picker: PickerData,
  permitId: number,
  skipHeader: boolean,
  ignoreCase = true,
): ImportPlan {
  const body = skipHeader ? text.replace(/\r\n?/g, '\n').split('\n').slice(1).join('\n') : text;
  const lines = parseBlock(body);
  const width = fields.length;
  const plan = planRows(lines.map((line) => line.slice(0, width)), fields, pickerResolver(fields, picker), permitId, ignoreCase);
  // By order (no matching): cells to the right of the last column are extra and block the write.
  const extraCells = lines
    .filter((line) => !line.every((cell) => cell.trim() === ''))
    .slice(0, MaxPastedRows)
    .reduce((sum, line) => sum + Math.max(0, line.length - width), 0);
  return { ...plan, extraCells };
}

/** Row form pickers as {@link LookupResolver}: label compared ignoring case and surrounding spaces. */
export function pickerResolver(fields: readonly PermitField[], picker: PickerData): LookupResolver {
  const idByLabel = new Map<string, Map<string, string>>();
  for (const field of fields) {
    if (field.column.type !== 'choice' && field.column.type !== 'link') continue;
    idByLabel.set(
      field.column.code,
      new Map(pickerOptions(field, picker).map((option) => [option.label.trim().toLowerCase(), option.value])),
    );
  }
  return {
    resolve: (field, text) => {
      const id = idByLabel.get(field.column.code)?.get(text.trim().toLowerCase());
      return id === undefined ? { reason: 'unknownValue' } : { id };
    },
  };
}

/** First NAE source id in the row (by order of NAE columns). */
function sourceOf(form: Readonly<Record<string, string>>, naeColumns: readonly string[]): string | null {
  for (const code of naeColumns) {
    const id = form[code];
    if (id !== undefined && id !== '') return id;
  }
  return null;
}

/**
 * Rows (cells already in `fields` order) → batch of new rows. References are read by `resolver` (by code or name on the server, or
 * pickers); empty Region/Area are filled from the NAE source (`resolver.derive`) and marked. A row with an unrecognized cell
 * does not go to the write ("all or nothing", decision 19.10).
 */
export function planRows(
  lines: readonly (readonly string[])[],
  fields: readonly PermitField[],
  resolver: LookupResolver,
  permitId: number,
  ignoreCase = true,
): ImportPlan {
  const parsed = parsePastedLines(lines, fields.map((field) => field.column));
  const issues: ImportIssue[] = parsed.issues.map((issue) => ({ ...issue }));
  const bad = new Set<number>(parsed.issues.map((issue) => issue.row));
  const derived: DerivedMark[] = [];
  const underived: UnderivedMark[] = [];
  const derivable = new Set(resolver.derivable ?? []);
  const naeColumns = resolver.naeColumns ?? [];
  let pending = false;

  const rows: ImportRow[] = parsed.rows.map((row, position) => {
    const index = position + 1;
    const form: Record<string, string> = {};

    for (const field of fields) {
      const { column } = field;
      const value = row.values[column.code];
      let cell = isoText(value);

      if (isLookup(column) && cell !== '') {
        const hit = resolver.resolve(field, cell);
        if (hit === null) {
          pending = true;
          bad.add(index);
          cell = '';
        } else if ('reason' in hit) {
          issues.push({ row: index, column: column.code, text: cell, reason: hit.reason });
          bad.add(index);
          cell = '';
        } else {
          cell = hit.id;
        }
      }

      if (column.type === 'number' && field.source.dataType === 'Int' && typeof value === 'number' && !Number.isInteger(value)) {
        issues.push({ row: index, column: column.code, text: String(value), reason: 'integer' });
        bad.add(index);
      }
      form[column.code] = cell;
    }

    // Region/Area from the NAE source: only empty cells, only an unambiguous match (server).
    const source = derivable.size > 0 ? sourceOf(form, naeColumns) : null;
    if (source !== null && resolver.derive !== undefined) {
      const cells = resolver.derive(source);
      for (const field of fields) {
        const code = field.column.code;
        if (!derivable.has(code) || form[code] !== '' || (row.values[code] ?? null) !== null) continue;
        const hit = cells?.get(code);
        if (hit === undefined) continue;
        if ('id' in hit) {
          form[code] = hit.id;
          derived.push({ row: index, column: code, label: hit.label });
        } else if (field.column.required === true) {
          issues.push({ row: index, column: code, text: hit.reason, reason: 'notDerived' });
          bad.add(index);
        } else {
          underived.push({ row: index, column: code, reason: hit.reason });
        }
      }
    }

    return { index, item: newRowItem(`row-${String(index)}`, permitId, fields, form), clean: !bad.has(index) };
  });

  markDuplicateKeys(rows, fields, issues, bad, ignoreCase);

  return {
    rows: rows.map((row) => (bad.has(row.index) && row.clean ? { ...row, clean: false } : row)),
    issues,
    extraCells: parsed.extraCells,
    derived,
    underived,
    pending,
  };
}

/** Unresolved reference-column value in total: column, text, reason, and how many rows. */
export interface UnresolvedGroup {
  readonly column: string;
  readonly text: string;
  readonly reason: ImportIssueReason;
  readonly rows: number;
}

/** Distinct unresolved values per column (with row counts) - the list in the preview BEFORE any write. */
export function unresolvedGroups(issues: readonly ImportIssue[]): UnresolvedGroup[] {
  const groups = new Map<string, UnresolvedGroup>();
  for (const issue of issues) {
    if (!LookupReasons.includes(issue.reason)) continue;
    const key = `${issue.column}\u0000${issue.text.trim().toLowerCase()}\u0000${issue.reason}`;
    const found = groups.get(key);
    groups.set(key, found === undefined ? { column: issue.column, text: issue.text, reason: issue.reason, rows: 1 } : { ...found, rows: found.rows + 1 });
  }
  return [...groups.values()];
}

/**
 * Duplicates of the composite key INSIDE the file (across the whole batch, not per chunk): `dryRun` of each chunk sees only the database
 * and its own chunk, so a duplicate between rows 1 and 501 would pass validation and fail on writing the second chunk.
 * Key - the values of the columns with `key`, in the form of the batch, reduced by the same `canonicalKey` (`registries/keys/normalizeKey.ts`,
 * twin of the server `RegistryKeyNormalizer` on a shared fixture) as the registries grid: key field types
 * (number, boolean, date, `Lookup` id, text with NFC, collapsed and trimmed spaces), case — per `ignoreCase`.
 * The `PERMIT` composition field is the same for all rows, so it does not take part in the comparison.
 * ⚠ `ignoreCase`: it is absent from the client data (permit type DTO). The server creates the `PRM_*` registry primary key on
 * type publication with `IgnoreCase = true` and leaves the existing one as is (`PublishPermitTypeHandler.KeysAsync`), hence default `true`.
 * A row with an empty key part (`canonicalKey` = `null`) is not counted: that is a "required field", named by the server.
 * A value that does not fit the key type (`canonicalKey` throws) is not counted either: the cell check will name it.
 * The remark is set on BOTH rows of the pair (and on all rows of the group).
 */
function markDuplicateKeys(
  rows: readonly ImportRow[],
  fields: readonly PermitField[],
  issues: ImportIssue[],
  bad: Set<number>,
  ignoreCase: boolean,
): void {
  const keyFields = fields.filter((field) => field.column.key === true);
  if (keyFields.length === 0) return;
  const keys = keyFields.map((field) => field.column.code);

  const groups = new Map<string, number[]>();
  for (const row of rows) {
    const parts = keyFields.map((field): KeyPart => {
      const raw = row.item.values?.[field.column.code];
      const value = typeof raw === 'string' ? raw : null;
      const type = keyPartType(field.source.dataType);
      return { type, value: type === 'Bool' && typeof value === 'string' ? value === 'true' : value };
    });

    let canonical: string | null;
    try {
      canonical = canonicalKey(parts, ignoreCase);
    } catch {
      // A value of a type other than the key: that is a cell remark (`number`/`date`...), not a duplicate.
      continue;
    }
    if (canonical === null) continue;
    groups.set(canonical, [...(groups.get(canonical) ?? []), row.index]);
  }

  for (const indexes of groups.values()) {
    if (indexes.length < 2) continue;
    for (const index of indexes) {
      const raw = keys.map((code) => rows.find((row) => row.index === index)?.item.values?.[code] ?? '');
      issues.push({ row: index, column: keys.join(','), text: raw.join(' + '), reason: 'duplicateKey' });
      bad.add(index);
    }
  }
}

/** Permit column type → key part type; an unknown type is compared as text. */
function keyPartType(dataType: string): KeyPartType {
  switch (dataType) {
    case 'Int':
    case 'Decimal':
    case 'Bool':
    case 'Date':
    case 'Lookup':
      return dataType;
    default:
      return 'String';
  }
}

/** A plan row that failed server validation, and why. */
export interface RowFailure {
  readonly index: number;
  readonly messages: readonly string[];
}

export interface BatchRun {
  /** How many rows were written (for a `dryRun` pass — how many would pass). */
  readonly ok: number;
  readonly failures: readonly RowFailure[];
  /** The pass was aborted by a chunk refusal during the write (only a real race: someone else's change between validation and write; duplicates inside the file are caught by `planImport`). */
  readonly stopped: boolean;
  /** How many chunks were written before the stop. */
  readonly chunksWritten: number;
  /** Validation of ALL chunks before the write rejected rows: nothing was written. */
  readonly refused: boolean;
}

/** CSV file size limit, bytes (5 MB): a larger one is not read. */
export const MaxImportFileMb = 5;
export const MaxImportFileBytes = MaxImportFileMb * 1024 * 1024;

/** The plan can be validated and written only as a whole: no remarks, no extra cells, and at least one row. */
export function isPlanClean(plan: ImportPlan): boolean {
  return plan.rows.length > 0 && plan.issues.length === 0 && plan.extraCells === 0 && plan.pending !== true;
}

/** One pass through all chunks with `dryRun`: row errors by plan numbers. */
async function sweepDryRun(
  code: string,
  rows: readonly ImportRow[],
  byClient: ReadonlyMap<string, number>,
  onProgress: (done: number) => void,
): Promise<{ ok: number; failures: RowFailure[] }> {
  const failures: RowFailure[] = [];
  let ok = 0;
  for (let start = 0; start < rows.length; start += ImportChunk) {
    const chunk = rows.slice(start, start + ImportChunk);
    const result = await saveBatch(code, chunk.map((row) => row.item), true);
    failures.push(
      ...result.rows
        .filter((row) => row.errors.length > 0)
        .map((row) => ({
          index: byClient.get(row.clientRowId) ?? 0,
          messages: row.errors.map((error) => serverMessage(error.messageKey, error.params)),
        })),
    );
    ok += result.rows.filter((row) => row.errors.length === 0).length;
    onProgress(start + chunk.length);
  }
  return { ok, failures };
}

/**
 * "All or nothing" (decision 19.10). `dryRun` goes through all chunks and collects row errors. A real write FIRST
 * runs `dryRun` of all chunks and, if the server rejected at least one row, writes nothing (`refused`); only a clean
 * validation opens the chunked write. A refusal of a middle chunk already during the write (race with someone else's edit) —
 * `stopped`: the previous chunks stay, this is a known limit (FEATURE-PERMITS.md).
 */
export async function runImport(
  code: string,
  rows: readonly ImportRow[],
  dryRun: boolean,
  onProgress: (done: number, total: number) => void,
): Promise<BatchRun> {
  const byClient = new Map(rows.map((row) => [row.item.clientRowId, row.index]));
  const total = dryRun ? rows.length : rows.length * 2;

  const verified = await sweepDryRun(code, rows, byClient, (done) => onProgress(done, total));
  if (dryRun) return { ok: verified.ok, failures: verified.failures, stopped: false, chunksWritten: 0, refused: false };
  if (verified.failures.length > 0) {
    return { ok: 0, failures: verified.failures, stopped: false, chunksWritten: 0, refused: true };
  }

  let ok = 0;
  let chunksWritten = 0;
  for (let start = 0; start < rows.length; start += ImportChunk) {
    const chunk = rows.slice(start, start + ImportChunk);
    const result = await saveBatch(code, chunk.map((row) => row.item), false);
    onProgress(rows.length + start + chunk.length, total);
    if (!result.applied) {
      const failures = result.rows
        .filter((row) => row.errors.length > 0)
        .map((row) => ({
          index: byClient.get(row.clientRowId) ?? 0,
          messages: row.errors.map((error) => serverMessage(error.messageKey, error.params)),
        }));
      return { ok, failures, stopped: true, chunksWritten, refused: false };
    }
    ok += chunk.length;
    chunksWritten += 1;
  }
  return { ok, failures: [], stopped: false, chunksWritten, refused: false };
}

/** CSV/TSV from a file → text with tabs between cells (paste format). The delimiter is the most frequent one in the first row. */
export function delimitedToTabs(text: string): string {
  const source = text.replace(/^﻿/, '');
  const firstLine = source.split(/\r?\n/, 1)[0] ?? '';
  const delimiter = [';', ',', '\t']
    .map((candidate) => ({ candidate, count: firstLine.split(candidate).length }))
    .sort((a, b) => b.count - a.count)[0]?.candidate ?? ',';

  const rows: string[][] = [[]];
  let cell = '';
  let quoted = false;
  const push = (): void => {
    rows[rows.length - 1]?.push(cell);
    cell = '';
  };

  for (let index = 0; index < source.length; index += 1) {
    const char = source.charAt(index);
    if (quoted) {
      if (char === '"' && source.charAt(index + 1) === '"') {
        cell += '"';
        index += 1;
      } else if (char === '"') {
        quoted = false;
      } else {
        cell += char === '\n' || char === '\r' || char === '\t' ? ' ' : char;
      }
    } else if (char === '"') {
      quoted = true;
    } else if (char === delimiter) {
      push();
    } else if (char === '\n' || char === '\r') {
      if (char === '\r' && source.charAt(index + 1) === '\n') index += 1;
      push();
      rows.push([]);
    } else {
      cell += char;
    }
  }
  push();

  return rows
    .filter((row) => row.some((value) => value.trim() !== ''))
    .map((row) => row.map((value) => value.replace(/\t/g, ' ')).join('\t'))
    .join('\n');
}
