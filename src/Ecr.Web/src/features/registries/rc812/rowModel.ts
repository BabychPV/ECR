import type { components } from '@/api/schema';
import type { RegistryBatchItem, RegistryBatchResult, RegistryRow } from '@/features/registries/rows/api';
import { keepTyped } from '@/features/registries/rows/changedMeanwhile';
import { t } from '@/shared/i18n';
import { normalizeUserDecimal } from '@/shared/format/userDecimal';
import { canonicalKey, type KeyPart, type KeyPartType } from '@/features/registries/keys/normalizeKey';

/**
 * The registry data table editor model (`FR-8.12`, FEATURE-REGISTRY-TABLES §8.4).
 *
 * ⚠ Pure logic only: what changed, what of it goes into the batch (`POST …/entries/batch`), where the key duplicate
 * is and which cell a report error belongs to. Components do not compute this themselves — so every
 * rule has a test without rendering.
 */

export type RegistryField = components['schemas']['RegistryFieldDto'];
export type RegistryKey = components['schemas']['RegistryKeyDto'];

/** Unsaved row state. The row key is `e:<id>` for an existing one, `n:<seq>` for a new one. */
export interface RowDraft {
  readonly rowKey: string;
  /** Existing entry; `null` — a new row. */
  readonly id: number | null;
  /** The row `version` from `GET …/rows` — the batch `baseVersion` (`D-166`). */
  readonly baseVersion: string | null;
  /** Code of a new entry for a registry with a manual code. */
  readonly code: string | null;
  /** Changed values: field code → string in the `value` representation; `null` — clear. */
  readonly values: Readonly<Record<string, string | null>>;
  /** Labels of the chosen `Lookup`/`Unit` targets — so the cell shows a name, not an id. */
  readonly displays: Readonly<Record<string, string>>;
  /** Marked for deletion (reversible until saved). */
  readonly deleted: boolean;
}

export const existingRowKey = (id: number): string => `e:${String(id)}`;

/** Empty state of an existing row — the first edit starts from it. */
export function draftOf(row: RegistryRow): RowDraft {
  return {
    rowKey: existingRowKey(row.id),
    id: row.id,
    baseVersion: row.version,
    code: null,
    values: {},
    displays: {},
    deleted: false,
  };
}

/** New row. */
export function newDraft(seq: number): RowDraft {
  return { rowKey: `n:${String(seq)}`, id: null, baseVersion: null, code: '', values: {}, displays: {}, deleted: false };
}

/** Cell edit. A value that returned to the saved one is removed from the draft. */
export function setCell(
  draft: RowDraft,
  row: RegistryRow | undefined,
  field: string,
  value: string | null,
  display?: string,
): RowDraft {
  const normalized = value === null || value.trim() === '' ? null : value.trim();
  const stored = row?.values[field]?.value ?? null;
  const values = { ...draft.values };
  const displays = { ...draft.displays };

  if (row !== undefined && normalized === stored) {
    delete values[field];
    delete displays[field];
  } else {
    values[field] = normalized;
    if (display !== undefined) displays[field] = display;
    else delete displays[field];
  }

  return { ...draft, values, displays };
}

/**
 * A number entered by a person → invariant notation (`12,5` → `12.5`, `1 000` → `1000`) for
 * `Int`/`Decimal` fields; other types and the ambiguous (`1,234`) — as is, `validateCell` will name them.
 *
 * ⚠ It is the invariant string that goes into the batch: the server reads it the same in any language, and the same
 * paste from ru/kz Excel does not turn red just because of a comma.
 */
export function normalizeCellInput(field: Pick<RegistryField, 'dataType'>, value: string | null): string | null {
  if (value === null || (field.dataType !== 'Int' && field.dataType !== 'Decimal')) return value;
  const read = normalizeUserDecimal(value);
  return read.kind === 'number' ? read.text : value;
}

/** Effective cell value: the edit, otherwise the saved one. */
export function cellValue(row: RegistryRow | undefined, draft: RowDraft | undefined, field: string): string | null {
  if (draft !== undefined && field in draft.values) return draft.values[field] ?? null;
  return row?.values[field]?.value ?? null;
}

/** What to show in a cell: for `Lookup` — the target name, not the id (`FR-8.8`); for `Unit` — the server gives its code, `useCellText` its name. */
export function cellDisplay(row: RegistryRow | undefined, draft: RowDraft | undefined, field: string): string {
  if (draft !== undefined && field in draft.values) {
    return draft.displays[field] ?? draft.values[field] ?? '';
  }
  const stored = row?.values[field];
  return stored?.display ?? stored?.value ?? '';
}

/** The draft over the entry as it is stored now (F445): the next save goes with its version. `both` - what the save would write over. */
export function rebase(draft: RowDraft, was: RegistryRow | undefined, now: RegistryRow): { readonly draft: RowDraft; readonly both: readonly string[] } {
  const stored = (row: RegistryRow): Record<string, string | null> =>
    Object.fromEntries(Object.entries(row.values).map(([field, value]) => [field, value.value]));
  const { values, both } = keepTyped(was === undefined ? undefined : stored(was), draft.values, stored(now));
  return { draft: { ...draft, baseVersion: now.version, values }, both };
}

/** Whether the draft has anything to save. */
export function isDirty(draft: RowDraft): boolean {
  if (draft.id === null) return !draft.deleted;
  return draft.deleted || Object.keys(draft.values).length > 0;
}

/**
 * Value check before the server. Returns the refusal kind or `null` (the text is `checkText`).
 *
 * ⚠ The number is read by the server's rules (`CultureNumberReader`, `normalizeUserDecimal`):
 * `12,5` is 12.5 in any language and is not a refusal here. Only `1,234` is ambiguous (comma and exactly
 * three digits — thousands or fraction?) — `ambiguous`, and the person learns of it before saving.
 */
export type CellCheck = 'required' | 'notInteger' | 'ambiguous' | 'notNumber' | 'notDate' | 'notBool';

export function validateCell(field: RegistryField, value: string | null): CellCheck | null {
  if (value === null) return field.isRequired ? 'required' : null;

  switch (field.dataType) {
    case 'Int': {
      const read = normalizeUserDecimal(value);
      return read.kind === 'number' && /^-?\d+$/.test(read.text) ? null : 'notInteger';
    }
    case 'Decimal': {
      const read = normalizeUserDecimal(value);
      return read.kind === 'number' ? null : read.kind;
    }
    case 'Date':
      return isIsoDate(value) ? null : 'notDate';
    case 'Bool':
      return value === 'true' || value === 'false' ? null : 'notBool';
    default:
      return null;
  }
}

/** Cell check refusal text — as literals, so the catalog guard sees every key. */
export function checkText(check: CellCheck): string {
  switch (check) {
    case 'required':
      return t('registries.data.required');
    case 'notInteger':
      return t('registries.data.notInteger');
    case 'ambiguous':
      return t('registries.data.decimalDot');
    case 'notNumber':
      return t('registries.data.notNumber');
    case 'notDate':
      return t('registries.data.notDate');
    case 'notBool':
      return t('registries.data.notBool');
  }
}

function isIsoDate(value: string): boolean {
  const match = /^(\d{4})-(\d{2})-(\d{2})$/.exec(value);
  if (match === null) return false;
  const [year, month, day] = [Number(match[1]), Number(match[2]), Number(match[3])];
  const date = new Date(Date.UTC(year, month - 1, day));
  return date.getUTCFullYear() === year && date.getUTCMonth() === month - 1 && date.getUTCDate() === day;
}

/**
 * Batch from drafts. An existing row carries only the changed fields and its `baseVersion`; a new one — all
 * filled in. A new row marked for deletion does not go to the server at all.
 */
export function toBatch(drafts: Iterable<RowDraft>): RegistryBatchItem[] {
  const items: RegistryBatchItem[] = [];

  for (const draft of drafts) {
    if (!isDirty(draft)) continue;

    if (draft.deleted) {
      items.push({ clientRowId: draft.rowKey, op: 'delete', id: draft.id, code: null, baseVersion: draft.baseVersion, values: null });
      continue;
    }

    const values: Record<string, string | null> = {};
    for (const [field, value] of Object.entries(draft.values)) {
      if (draft.id === null && value === null) continue;
      values[field] = value;
    }

    items.push({
      clientRowId: draft.rowKey,
      op: 'upsert',
      id: draft.id,
      code: draft.id === null && draft.code !== null && draft.code.trim() !== '' ? draft.code.trim() : null,
      baseVersion: draft.id === null ? null : draft.baseVersion,
      values,
    });
  }

  return items;
}

/** Grid row for duplicate search: the row key and the effective values. */
export interface KeyedRow {
  readonly rowKey: string;
  readonly values: Readonly<Record<string, string | null>>;
}

/** Key duplicate among grid rows: which key and with which row (number from 1). */
export interface DuplicateMark {
  readonly keyCode: string;
  readonly otherRow: number;
}

/**
 * Duplicates of active keys among grid rows — visible instantly, before `dryRun` (§8.4 "Live checks").
 *
 * ⚠ The same canonical string as on the server (`normalizeKey.ts`, shared fixture): otherwise the
 * grid would highlight a duplicate the server does not see. A row with an empty key part is not
 * counted (`D-153`).
 */
export function duplicateKeys(
  rows: readonly KeyedRow[],
  keys: readonly RegistryKey[],
  fields: readonly RegistryField[],
): Map<string, DuplicateMark> {
  const marks = new Map<string, DuplicateMark>();
  const byCode = new Map(fields.map((f) => [f.code, f]));

  for (const key of keys) {
    if (!key.isActive) continue;
    const seen = new Map<string, number>();

    rows.forEach((row, index) => {
      const parts: KeyPart[] = [];
      for (const code of key.fieldCodes) {
        const field = byCode.get(code);
        if (field === undefined) return;
        parts.push(keyPart(field.dataType as KeyPartType, row.values[code] ?? null));
      }

      let canonical: string | null;
      try {
        canonical = canonicalKey(parts, key.ignoreCase);
      } catch {
        // The value is not of the right type yet — the cell check will show it, not the key.
        return;
      }
      if (canonical === null) return;

      const first = seen.get(canonical);
      if (first === undefined) {
        seen.set(canonical, index);
        return;
      }
      if (!marks.has(row.rowKey)) marks.set(row.rowKey, { keyCode: key.code, otherRow: first + 1 });
      const firstKey = rows[first]?.rowKey;
      if (firstKey !== undefined && !marks.has(firstKey)) marks.set(firstKey, { keyCode: key.code, otherRow: index + 1 });
    });
  }

  return marks;
}

function keyPart(type: KeyPartType, value: string | null): KeyPart {
  if (type === 'Bool') return { type, value: value === null ? null : value === 'true' };
  return { type, value };
}

/** A report error bound to a row and field (`null` — the whole row). */
export interface CellProblem {
  readonly field: string | null;
  readonly messageKey: string;
  readonly params: Readonly<Record<string, string>>;
}

/** Batch report errors by row key. */
export function problemsByRow(result: RegistryBatchResult): Map<string, CellProblem[]> {
  const map = new Map<string, CellProblem[]>();
  for (const row of result.rows) {
    if (row.errors.length === 0) continue;
    map.set(
      row.clientRowId,
      row.errors.map((error) => ({ field: error.field, messageKey: error.messageKey, params: error.params })),
    );
  }
  return map;
}

/**
 * Excel clipboard → matrix: tab between columns, line break between rows, a trailing empty
 * row (Excel ends the buffer with a line break) is dropped.
 *
 * ⚠ The same behaviour as `features/grid/clipboard.ts` `parseClipboard`, but NOT an import from there:
 * Rollup puts the shared module with the document grid into a separate chunk, and the `DocumentPage` route
 * got 0.5 KB gzip heavier with a 1 KB margin (budget `D-132`).
 */
export function parseBlock(text: string): string[][] {
  const lines = text.replace(/\r\n?/g, '\n').split('\n');
  while (lines.length > 0 && lines[lines.length - 1] === '') lines.pop();
  return lines.map((line) => line.split('\t'));
}

/** Edits of one paste: a grid row (index, may be beyond the boundary — then a new row) and a field. */
export interface PastedCell {
  readonly rowIndex: number;
  readonly field: string;
  readonly text: string;
}

/**
 * Pasting a block from Excel (`Ctrl+V`, §8.4): a rectangle of values from the active cell to the right and
 * down. Columns past the last field are dropped, rows past the last one become new rows.
 */
export function planBlockPaste(
  matrix: readonly (readonly string[])[],
  startRow: number,
  startColumn: number,
  columns: readonly string[],
): PastedCell[] {
  const cells: PastedCell[] = [];
  matrix.forEach((line, r) => {
    line.forEach((text, c) => {
      const field = columns[startColumn + c];
      if (field === undefined) return;
      cells.push({ rowIndex: startRow + r, field, text: text.trim() });
    });
  });
  return cells;
}

/** Paste text for `Bool`: yes/no in several common forms. */
export function pastedBool(text: string): string | null {
  const value = text.trim().toLowerCase();
  if (['true', '1', 'yes', 'y', 'да', 'так', 'иә'].includes(value)) return 'true';
  if (['false', '0', 'no', 'n', 'нет', 'ні', 'жоқ'].includes(value)) return 'false';
  return null;
}
