import type { ReactNode } from 'react';

/**
 * Types of the list table (`KIT.md` §6.5, directive No. 15 §2, Layer 3).
 *
 * ⛔ Deliberately a separate file from `DataTable.tsx`: `FilterBar` and the future
 * `ListPage` describe columns without mounting the table itself, and importing for
 * a single type would drag Mantine `Table` and `ScrollArea` into a chunk where
 * there is no table at all (`D-132` — the route budget is 250 KB, the tightest already at
 * 245.6).
 */

/** Sort direction. */
export type SortDirection = 'asc' | 'desc';

/** What is currently sorted; `null` — the order is as it came from the server. */
export interface SortState {
  readonly key: string;
  readonly direction: SortDirection;
}

/** One scalar value by which a column is compared. */
export type SortScalar = string | number | boolean | null | undefined;

/**
 * The value by which a column is compared: a scalar or a tuple of scalars.
 *
 * ⚠ A tuple is compared element by element — first element, on a tie the second, and
 * so on. It is needed where a column groups rows and inside a group
 * another field sets the order (dimension → unit code): gluing two fields
 * into one string would mean relying on how the collator places the separator, and
 * `Intl.Collator` skips control characters entirely.
 */
export type SortKey = SortScalar | readonly SortScalar[];

/**
 * Table column (`KIT.md` §6.5).
 *
 * ⚠ `label` comes as a PROP, not from the catalog by a derived key: the kit does not
 * know what this screen calls its field, and inventing a key `table.<key>` would mean
 * showing the screen reader `⟦table.code⟧` on every list (`D-138`). The caller
 * passes a ready `t('documents.key')` — exactly as already done by
 * `PageHeader.back.label`.
 */
export interface DataTableColumn<Row> {
  /** Column identifier: the sort key and the React key. */
  readonly key: string;

  /** Header label. A ready UI string, not a catalog key. */
  readonly label: string;

  /**
   * A numeric column is a MAGNITUDE: right-aligned, monospaced, numeric sorting
   * of decimal strings and locale formatting (digit separators, fraction up to
   * `CellFractionCeiling` digits) (`KIT.md` §6.5 `num`).
   *
   * ⚠ Right alignment is not decoration: in a column of numbers of different
   * length only it lets the eye compare orders of magnitude.
   *
   * ⛔ Only `num` enables number formatting. A `number` field of a column WITHOUT `num`
   * is drawn as is (`String`): the identifier `1234` shown as `1,234` is a
   * number that does not exist in the database and by which nothing can be found. A counter that
   * needs digit separators must say `num` explicitly.
   */
  readonly num?: boolean | undefined;

  /**
   * Show the value of a numeric column EXACTLY as it came: without
   * rounding, without digit separators, without the local decimal sign.
   * Makes sense only together with `num` — alignment, monospacing and numeric
   * sorting remain from it.
   *
   * ⛔ For columns where every digit is the answer (a unit multiplier
   * `0.4535923700`): rounding to three digits would erase it into `0.454`.
   * A string from the API is shown verbatim, including the column scale
   * (`'0.5000000000'`), because it is for these digits that `decimal` travels as a string
   * (`e470777a`); `number` — via `String`, without `Intl`.
   *
   * ⚠ The default of `num` (three digits) is NOT changed by this — it is an open decision, and
   * a column opts out of it by name, not all at once.
   */
  readonly exact?: boolean | undefined;

  /** Monospaced text without right alignment (codes, keys). */
  readonly mono?: boolean | undefined;

  /**
   * Whether this column can be sorted by. Default — yes.
   *
   * ⚠ `false` is set where the order is undefined: a column with action buttons
   * or with a node that has no scalar value.
   */
  readonly sortable?: boolean | undefined;

  /**
   * The value for comparison, if the cell draws something other than it.
   *
   * ⛔ Without this, sorting of a column drawn by `render` would compare
   * `undefined` with `undefined` — that is, silently do nothing. That is why
   * `sortable` is enabled by default only where the value CAN BE OBTAINED:
   * `sortValue`, or the `row[key]` field.
   */
  readonly sortValue?: ((row: Row) => SortKey) | undefined;

  /** Cell content. Without it the `row[key]` field is taken. */
  readonly render?: ((row: Row) => ReactNode) | undefined;

  /** Minimum width. ⚠ Exactly minimum (`FV-14.30`): a longer translation grows. */
  readonly minWidth?: number | string | undefined;

  /** Tooltip on hovering over the header. */
  readonly title?: string | undefined;
}

/**
 * Limit `L5`: a list table has no more than seven columns, the rest go in the row
 * drawer (`KIT.md` §1.7, directive No. 15 §0).
 */
export const MaxColumns = 7;
