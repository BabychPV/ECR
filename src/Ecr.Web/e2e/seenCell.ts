/** A row of `GET …/tables/{id}` as far as a direct `PATCH …/cells` needs it. */
export interface SeenRow {
  readonly rowKey: string;
  readonly rowVersion: string;
  readonly cells?: Readonly<Record<string, unknown>>;
}

/**
 * A cell of a direct `PATCH …/cells` with the value it replaces, as the page sends it.
 *
 * ⛔ In a table with months in columns the server refuses a cell kept in another month's row (another month's column, a
 * column shared by the year) when the save does not say what the cell held.
 */
export function overSeen<T extends { readonly columnCode: string }>(row: SeenRow | undefined, cell: T): T & { expected: { value: unknown } } {
  return { ...cell, expected: { value: row?.cells?.[cell.columnCode] ?? null } };
}
