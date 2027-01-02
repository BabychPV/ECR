import { normalizeUserDecimal } from '@/shared/format/userDecimal';
import type { RegistryBatchItem, RegistryBatchResult, RegistryRow } from '../rows/api';
import { keepTyped } from '../rows/changedMeanwhile';

/**
 * Unsaved changes of one master-detail panel (`FR-8.16`): server rows plus edits,
 * new and marked-for-deletion rows. They are saved as ONE batch (`POST …/entries/batch`) —
 * so the aggregate rule "composition Σ = 100" checks the state after the whole batch, not after each
 * row (FEATURE-REGISTRY-TABLES §6, "aggregate rules and row-by-row entry").
 */
export interface PendingRow {
  /** Stable row key: `e<id>` for an existing one, `clientRowId` for a new one. */
  readonly key: string;
  /** The entry; `null` — a new one. */
  readonly id: number | null;
  /** Entry code; for a new one — entered by the person (empty — `CodeMode = Auto`). */
  readonly code: string;
  /** Name from the server. */
  readonly display: string;
  /** Concurrency token from `GET …/rows`; returned as `baseVersion`. */
  readonly version: string | null;
  /** Current values by field codes (as strings, as the server returns them). */
  readonly values: Readonly<Record<string, string>>;
  /** Values from the server — the edit is compared with them. */
  readonly original: Readonly<Record<string, string>>;
  /** Value labels from the server (`Lookup` — the target name). */
  readonly displays: Readonly<Record<string, string>>;
  /** Marked for deletion (an existing row; a new one is simply removed). */
  readonly deleted: boolean;
}

/** A server row → a panel row without changes. */
export function fromServer(row: RegistryRow): PendingRow {
  const values: Record<string, string> = {};
  const displays: Record<string, string> = {};

  for (const [field, value] of Object.entries(row.values)) {
    values[field] = value.value ?? '';
    if (value.display !== null) displays[field] = value.display;
  }

  return {
    key: `e${row.id}`,
    id: row.id,
    code: row.code,
    display: row.display,
    version: row.version,
    values,
    original: values,
    displays,
    deleted: false,
  };
}

/**
 * A new part row.
 *
 * ⛔ The composition field is filled in EXACTLY by the parent chosen in the panel above. This is what
 * `FR-8.16`: "edited as one master-detail table without entering identifiers by hand".
 *
 * @param key The client-side row key (the batch `clientRowId`).
 * @param composition The composition field and the parent; `null` — a row of the top panel.
 */
export function newRow(key: string, composition: { field: string; parentId: number } | null): PendingRow {
  const values = composition === null ? {} : { [composition.field]: String(composition.parentId) };

  return {
    key,
    id: null,
    code: '',
    display: '',
    version: null,
    values,
    original: {},
    displays: {},
    deleted: false,
  };
}

/** Changes a row field value. */
export function setValue(rows: readonly PendingRow[], key: string, field: string, value: string): PendingRow[] {
  return rows.map((row) => (row.key === key ? { ...row, values: { ...row.values, [field]: value } } : row));
}

/** Changes the code of a new row (an existing row's code does not change). */
export function setCode(rows: readonly PendingRow[], key: string, code: string): PendingRow[] {
  return rows.map((row) => (row.key === key && row.id === null ? { ...row, code } : row));
}

/** Marks a row for deletion or removes the mark; a new row is removed entirely. */
export function toggleDelete(rows: readonly PendingRow[], key: string): PendingRow[] {
  return rows
    .filter((row) => !(row.key === key && row.id === null))
    .map((row) => (row.key === key ? { ...row, deleted: !row.deleted } : row));
}

/** Fields whose values changed relative to the server. */
export function changedFields(row: PendingRow): string[] {
  const fields = new Set([...Object.keys(row.values), ...Object.keys(row.original)]);
  return [...fields].filter((field) => (row.values[field] ?? '') !== (row.original[field] ?? ''));
}

/** The edited row over the entry as it is stored now (F445). `both` - fields where the save would write over somebody else's value. */
export function rebase(row: PendingRow, now: RegistryRow): { readonly row: PendingRow; readonly both: readonly string[] } {
  const fresh = fromServer(now);
  const typed = Object.fromEntries(changedFields(row).map((field) => [field, row.values[field] ?? '']));
  const { values, both } = keepTyped(row.original, typed, fresh.values);
  return { row: { ...fresh, values: { ...fresh.values, ...values }, deleted: row.deleted }, both };
}

/** Whether the row has an unsaved change. */
export function isDirty(row: PendingRow): boolean {
  return row.id === null || row.deleted || changedFields(row).length > 0;
}

/** How many panel rows changed. */
export function dirtyCount(rows: readonly PendingRow[]): number {
  return rows.filter(isDirty).length;
}

/** A numeric field value → invariant notation (`12,5` → `12.5`); ambiguous and non-numeric — as is. */
function sent(field: string, value: string, numeric: ReadonlySet<string>): string {
  if (!numeric.has(field)) return value;
  const read = normalizeUserDecimal(value);
  return read.kind === 'number' ? read.text : value;
}

/**
 * The panel change batch.
 *
 * ⚠ An existing row sends only changed fields ("a field that is absent does not change"), and a cleared field
 * as `null`: the server would read an empty string as a value. A new row does not send empty fields.
 * `baseVersion` goes with every edit and deletion: someone else's change after opening is named by the server
 * `entryChanged`, not silently overwritten.
 *
 * ⚠ Numbers (`numeric` — codes of `Int`/`Decimal` fields) go in invariant notation by the server's
 * rules (`normalizeUserDecimal`): the same as in the registry data grid (rc812) and in Σ.
 * The ambiguous `1,234` goes as is — the server will name it `valueAmbiguousSeparator` in the row.
 */
export function batchItems(rows: readonly PendingRow[], numeric: ReadonlySet<string> = new Set()): RegistryBatchItem[] {
  const items: RegistryBatchItem[] = [];

  for (const row of rows) {
    if (row.id !== null && row.deleted) {
      items.push({ clientRowId: row.key, op: 'delete', id: row.id, code: null, baseVersion: row.version, values: null });
      continue;
    }

    if (row.id === null) {
      const values: Record<string, string> = {};
      for (const [field, value] of Object.entries(row.values)) {
        if (value.trim() !== '') values[field] = sent(field, value.trim(), numeric);
      }
      items.push({
        clientRowId: row.key,
        op: 'upsert',
        id: null,
        code: row.code.trim() === '' ? null : row.code.trim(),
        baseVersion: null,
        values,
      });
      continue;
    }

    const changed = changedFields(row);
    if (changed.length === 0) continue;

    const values: Record<string, string | null> = {};
    for (const field of changed) {
      const value = (row.values[field] ?? '').trim();
      values[field] = value === '' ? null : sent(field, value, numeric);
    }
    items.push({ clientRowId: row.key, op: 'upsert', id: row.id, code: null, baseVersion: row.version, values });
  }

  return items;
}

/** A batch row error, ready to show. */
export interface RowProblem {
  /** The field; `null` — the whole row. */
  readonly field: string | null;
  readonly messageKey: string;
  readonly params: Readonly<Record<string, string>>;
}

/** Batch report errors by row key. */
export function problemsByRow(result: RegistryBatchResult | null): Map<string, RowProblem[]> {
  const map = new Map<string, RowProblem[]>();
  for (const row of result?.rows ?? []) {
    if (row.errors.length === 0) continue;
    map.set(
      row.clientRowId,
      row.errors.map((error) => ({ field: error.field, messageKey: error.messageKey, params: error.params })),
    );
  }
  return map;
}
