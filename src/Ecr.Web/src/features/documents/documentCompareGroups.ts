import type {
  CellChange,
  DocumentCompare,
  RowChange,
} from '@/features/documents/documentVersionsApi';

/**
 * Difference of one table: changed cells and, separately, rows that appeared and
 * disappeared.
 *
 * ⛔ Three lists, not one merged list. Adding a row and changing a cell are different
 * events with different consequences: a changed number can be checked as "was → became", while
 * an added row has NOTHING to compare against. Merging them into one table would
 * show new rows as changes from an empty value — i.e. claim that
 * an empty cell used to be there, when there was no row at all.
 */
export interface TableDiff {
  readonly tableCode: string;
  readonly changes: readonly CellChange[];
  readonly addedRows: readonly RowChange[];
  readonly removedRows: readonly RowChange[];
}

/**
 * Splits the difference by table.
 *
 * ⚠ Table order is by code, and this is a client decision: the server returns three
 * independent lists, each with its own order, and "as it arrived" would mean the
 * same table sits in different places depending on which list it
 * appeared in first.
 *
 * ⚠ Inside a table the order of entries is NOT touched: sorting rows by
 * `rowKey` would invent an ordering that does not exist in the data (the row key
 * is a business key, not a number), and would diverge from the order in which the grid
 * shows the same rows.
 *
 * ⚠ A table that has ONLY added (or only deleted) rows gets into the
 * list on a par with the rest: otherwise an entirely new document table would vanish from
 * the comparison altogether.
 */
export function groupCompareByTable(compare: DocumentCompare): TableDiff[] {
  /** The same difference while it is still being filled. */
  interface Slot {
    tableCode: string;
    changes: CellChange[];
    addedRows: RowChange[];
    removedRows: RowChange[];
  }

  const byTable = new Map<string, Slot>();

  const slot = (tableCode: string): Slot => {
    const found = byTable.get(tableCode);
    if (found !== undefined) return found;

    const created: Slot = { tableCode, changes: [], addedRows: [], removedRows: [] };
    byTable.set(tableCode, created);

    return created;
  };

  for (const change of compare.changes) {
    slot(change.tableCode).changes.push(change);
  }

  for (const row of compare.addedRows) {
    slot(row.tableCode).addedRows.push(row);
  }

  for (const row of compare.removedRows) {
    slot(row.tableCode).removedRows.push(row);
  }

  return [...byTable.values()].sort((a, b) => a.tableCode.localeCompare(b.tableCode));
}

/**
 * Whether the versions are identical.
 *
 * ⛔ This is NOT the same as "no answer" (`L10`). A failed request and an empty
 * difference are two different statements: the first means "unknown", the second means "compared,
 * no differences". Showing the second instead of the first would assure
 * the person that the submission did not change, when in fact it was not compared.
 *
 * ⚠ All FOUR lists together, not just `changes`: a version in which a ROW
 * disappeared and no number changed is also not identical to the previous one — and likewise
 * a version in which ONLY the header changed (`headerChanges`, `FR-9.4`), while
 * no cell or table row was touched.
 */
export function isCompareEmpty(compare: DocumentCompare): boolean {
  return (
    compare.changes.length === 0 &&
    compare.addedRows.length === 0 &&
    compare.removedRows.length === 0 &&
    compare.headerChanges.length === 0
  );
}

/**
 * Human-readable header field name by code; the code itself if the resolve has not arrived yet or the
 * field was removed from the template version (`HeaderChangesBlock`, `DocumentVersionCompare.tsx`).
 *
 * ⚠ The map arrives READY (code → already localized name): `localized()` itself
 * needs the application context (language), which this pure module deliberately does not
 * have (the same principle that keeps date/bool formatting out of it is in the
 * `CompareValue` comment in `DocumentVersionCompare.tsx`).
 */
export function headerFieldLabel(
  labelByCode: ReadonlyMap<string, string>,
  code: string,
): string {
  return labelByCode.get(code) ?? code;
}

/** What we show instead of a value that is absent. */
const NoValue = '—';

/**
 * Cell value on screen — AS IT ARRIVED.
 *
 * ⛔ No number formatting whatsoever. The server compares cells as `decimal`
 * (`1.5` equals `1.50`) and returns both values as a STRING precisely because they cannot be passed through
 * `number`: `decimal(28,16)` does not fit into IEEE-754. Any
 * conversion here — `Number(value)`, `formatDecimal`, trimming trailing zeros —
 * would turn `1.50` into `1.5` on screen, i.e. show a SCALE that is not in
 * the document, while looking like an improvement.
 *
 * ⛔ And no comparison of our own: the "this is a change" decision was made by the server. A client
 * that adds "if the numbers are equal, do not show" here would create a second copy of the
 * decimal comparison rule, and it would diverge silently.
 *
 * ⚠ An empty value and `null` are the same dash: the server explicitly treats
 * a missing and an empty cell as equal, so showing them differently would
 * promise a difference that does not exist.
 */
export function compareCellText(value: string | null): string {
  return value === null || value === '' ? NoValue : value;
}

/**
 * How to show a cell value: the type from the submission snapshot (`oldType`/`newType`,
 * `CellChangeDto`) determines formatting, not the mere presence of text.
 *
 * ⚠ The decision about FORMATTING (date, boolean) is moved out of this pure module —
 * `formatDate` and the "yes"/"no" translation need the application context (language,
 * locale), which is not here and must not be (the same principle that already
 * keeps `compareCellText` free of `Intl`). This function only CLASSIFIES the value;
 * the formatting itself is at the call site, in the screen.
 */
type CompareCellDisplay =
  | { readonly kind: 'text'; readonly text: string }
  | { readonly kind: 'date'; readonly raw: string }
  | { readonly kind: 'bool'; readonly value: boolean };

/**
 * Classifies a cell value by type.
 *
 * ⛔ `ref` and `unit` do NOT carry the reference-entry code or the unit symbol — the
 * submission snapshot holds a raw identifier (`SubmissionPayload.Encode`:
 * `ValueRegistryEntryId`/`ValueUnitId` as a string, verified by
 * `DocumentCompareTests.Між_версіями_тип_входить_у_порівняння…`, where the entry
 * counts as a change `"5"` → `"6"`). Showing the CODE would require a separate
 * reference lookup by identifier, which the version comparison contract
 * does not have — so both types go as plain text, by the same
 * path as a number/text without a type (`null`).
 *
 * ⚠ Snapshots made before `9e494c44` have `oldType`/`newType` = null for ALL
 * types: old dates/bool/ref/unit will pass here as plain text. There is no
 * generation marker in the snapshot — this is a known and acceptable fact, not a defect of this
 * function.
 */
export function compareCellDisplay(value: string | null, type: string | null): CompareCellDisplay {
  if (value === null || value === '') return { kind: 'text', text: compareCellText(value) };
  if (type === 'date') return { kind: 'date', raw: value };
  if (type === 'bool') return { kind: 'bool', value: value === 'true' };

  return { kind: 'text', text: compareCellText(value) };
}
