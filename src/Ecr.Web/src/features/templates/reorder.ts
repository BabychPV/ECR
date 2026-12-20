/**
 * Reordering columns in the template constructor (`ФВ-2.6`): by dragging and
 * by "up/down" buttons as an accessible alternative (WCAG 2.5.7, 2.1.1).
 *
 * ⚠ The column order is a presentation layer field (`ColumnDef.Ordinal`,
 * `ChangeClassifier.PresentationFields`), so the write goes by the same
 * `PATCH …/presentation` as the "Appearance" dialog (`PresentationEditor.tsx`):
 * legal both in a draft and in a published version (`ФВ-7.2`), in one batch
 * that the server applies in one transaction. Reordering does not require a new
 * endpoint.
 *
 * Rows of a fixed table are reordered the same way (AN-15): `RowDef.Ordinal` is in
 * the whitelist of the presentation patch (`TemplateVersionStore.PresentationColumns`,
 * `("RowDef","Ordinal")`), the patch does not touch `LabelL10n`, so translations are intact. The difference is
 * only in `entityType` (`orderPatch`).
 */

/** One change of the presentation layer, as `PATCH …/presentation` accepts it. */
export interface PresentationChange {
  readonly entityType: string;
  readonly entityId: number;
  readonly field: string;
  readonly value: string | null;
}

/** A column in the order in which the version structure shows it. */
export interface Ordered {
  readonly id: number;
  readonly ordinal: number;
}

/** A copy of `items` where the element from position `from` stands at position `to`. */
export function moveItem<T>(items: readonly T[], from: number, to: number): T[] {
  const result = [...items];
  if (from === to || from < 0 || to < 0 || from >= items.length || to >= items.length) return result;

  const [moved] = result.splice(from, 1);
  if (moved !== undefined) result.splice(to, 0, moved);

  return result;
}

/**
 * The new `Ordinal` values after moving `from → to` — ONLY for columns
 * where it really changes.
 *
 * ⚠ The positions get THE SAME set of values that already existed (sorted):
 * "gaps" in numbering (0, 10, 20) and the table's place relative to the others stay
 * as they were, and only the columns between `from` and `to` change. A patch with extra
 * rows would write changes that did not happen into the audit (see `PresentationEditor`).
 *
 * ⛔ If the values repeat, the same scheme would give two columns the same
 * order — and a swap between them would be unnoticeable. Then the numbering
 * is aligned to `0…n−1`.
 */
export function ordinalChanges(
  items: readonly Ordered[],
  from: number,
  to: number,
): { readonly id: number; readonly ordinal: number }[] {
  const moved = moveItem(items, from, to);
  const sorted = items.map((item) => item.ordinal).sort((a, b) => a - b);
  const unique = new Set(sorted).size === sorted.length;

  const changes: { id: number; ordinal: number }[] = [];
  moved.forEach((item, index) => {
    const ordinal = unique ? (sorted[index] ?? index) : index;
    if (ordinal !== item.ordinal) changes.push({ id: item.id, ordinal });
  });

  return changes;
}

/** Entities whose order `PATCH …/presentation` changes. */
export type OrderedEntity = 'ColumnDef' | 'RowDef';

/** The `PATCH …/presentation` batch for reordering columns or rows. */
export function orderPatch(
  entityType: OrderedEntity,
  changes: readonly { readonly id: number; readonly ordinal: number }[],
): PresentationChange[] {
  return changes.map((change) => ({
    entityType,
    entityId: change.id,
    field: 'Ordinal',
    value: String(change.ordinal),
  }));
}

/** The `PATCH …/presentation` batch for reordering columns. */
export function columnOrderPatch(
  changes: readonly { readonly id: number; readonly ordinal: number }[],
): PresentationChange[] {
  return orderPatch('ColumnDef', changes);
}
