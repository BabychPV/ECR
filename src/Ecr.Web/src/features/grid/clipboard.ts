/**
 * Exchange with the Excel clipboard (criterion FQ-1 #3 and #4).
 *
 * ⚠ The most common reason a grid library is unsuitable. Therefore parsing and
 * assembly are extracted into **pure functions**: they can be verified without the DOM, without
 * the library and without the server, and they determine whether numbers land in the
 * right cells.
 */

import { numberLocale } from '@/shared/format';
import { t } from '@/shared/i18n';
import { readNumber } from './numberReading';
import type { ReadCell } from './pastedIdentifier';
import type { ClipboardMatrix } from './tsvClipboard';

/** The cell into which the pasted value lands. */
interface PasteTarget {
  rowKey: string;
  columnCode: string;
  value: string;
}

/** A cell that cannot be pasted into, and the reason. */
export interface PasteRejection {
  rowKey: string;
  columnCode: string;
  reason: string;
  /**
   * Why rejected: `guard` is permissions/"calculated by the system"/closed cell;
   * `ambiguous` means the number reads in two ways (T5-04: the window intro must
   * name exactly this reason, not "read-only"); `entry` means the text names no single entry of the list of the column.
   */
  kind: 'guard' | 'ambiguous' | 'entry';
}

/** Result of laying the clipboard out over the grid. */
interface PastePlan {
  /** What will be written; empty if there is at least one denied cell. */
  targets: PasteTarget[];
  /** Denied cells with reasons: shown to the user. */
  rejected: PasteRejection[];
  /**
   * F6-03: how many clipboard rows did not fit below the table and how many columns
   * to the right. They are not pasted (paste does not create rows that do not exist in
   * the document), but they do not vanish silently: the person is told how many were dropped.
   */
  clipped: { rows: number; columns: number };
}

/** Whether the cell can be written to, and if not, why. */
type CellGuard = (rowKey: string, columnCode: string) => string | null;

/**
 * Denial reason for an ambiguous number; `null` means the value is unambiguous.
 *
 * ⛔ Ambiguous is NOT guessed: `1,234` in the English interface is both
 * "one thousand two hundred thirty-four" and "one and two hundred thirty-four
 * thousandths", and any choice silently corrupts data by a factor of a thousand. The person sees
 * both readings and pastes an unambiguous notation.
 */
function ambiguityOf(value: string, locale: string): string | null {
  // ⚠ Without a comma there is no ambiguity (a dot is ambiguous only where it is
  // grouping, so both are checked). The fast exit holds FR-14.4
  // (500×60 in < 200 ms): in the full suite under load, full parsing of
  // every cell took 492 ms.
  if (!value.includes(',') && !value.includes('.')) return null;

  const reading = readNumber(value, locale);
  if (reading.kind !== 'ambiguous') return null;

  return t('grid.pasteAmbiguousNumber', {
    value: value.trim(),
    asGroup: reading.asGroup,
    asDecimal: reading.asDecimal,
  });
}

/**
 * Lays the clipboard out over the grid starting from the anchor cell.
 *
 * ⛔ **The presence of even one denied cell rejects the WHOLE batch.** Partial
 * application is forbidden at the API level (B04 §2.3), and the UI must not imitate it:
 * otherwise the user would see "pasted" and not notice that half of the
 * numbers did not land.
 *
 * ⛔ A denied cell also includes a cell with an AMBIGUOUS number (`readNumber`):
 * it is rejected the same way, with an explanation, and is not pasted
 * as a guessed value.
 *
 * ⚠ `isNumericColumn` narrows the ambiguity check to numeric columns.
 * Without it ALL columns are checked: it is safer to reject `1,234` in a
 * text column than to silently write `1.234` into a decimal one.
 *
 * ⚠ A clipboard larger than the grid is clipped, which is normal Excel behavior:
 * pasting at the corner of a table must not create rows that do not exist in the document.
 * ⛔ F6-03: but NOT silently. Before, the person saw "pasted" and did not notice that
 * two thirds of the copied rows did not land, exactly the consequence for which
 * the whole batch is rejected above. How many were dropped is in `clipped`.
 */
export function planPaste(
  matrix: ClipboardMatrix,
  rowKeys: readonly string[],
  columnCodes: readonly string[],
  anchor: { rowIndex: number; columnIndex: number },
  guard: CellGuard,
  isNumericColumn: (columnCode: string) => boolean = () => true,
  locale: string = numberLocale(),
  /** The text of the buffer (its row and column there) → what is stored: for a list column the entry. */
  read: (value: string, columnCode: string, row: number, column: number) => ReadCell = (value) => ({ value }),
): PastePlan {
  const targets: PasteTarget[] = [];
  const rejected: PasteRejection[] = [];

  for (let r = 0; r < matrix.length; r++) {
    const rowKey = rowKeys[anchor.rowIndex + r];
    if (rowKey === undefined) break;

    const row = matrix[r] ?? [];

    for (let c = 0; c < row.length; c++) {
      const columnCode = columnCodes[anchor.columnIndex + c];
      if (columnCode === undefined) break;

      const value = row[c] ?? '';
      const guarded = guard(rowKey, columnCode);
      const ambiguous =
        guarded === null && isNumericColumn(columnCode) ? ambiguityOf(value, locale) : null;

      if (guarded !== null) {
        rejected.push({ rowKey, columnCode, reason: guarded, kind: 'guard' });
        continue;
      }

      if (ambiguous !== null) {
        rejected.push({ rowKey, columnCode, reason: ambiguous, kind: 'ambiguous' });
        continue;
      }

      const cell = read(value, columnCode, r, c);
      if ('refused' in cell) {
        rejected.push({ rowKey, columnCode, reason: cell.refused, kind: 'entry' });
        continue;
      }

      targets.push({ rowKey, columnCode, value: cell.value });
    }
  }

  // ⚠ Counted from the clipboard, not from the loop: the loop stops at the edge of the table.
  const clipped = {
    rows: Math.max(0, anchor.rowIndex + matrix.length - rowKeys.length),
    columns: Math.max(
      0,
      anchor.columnIndex + matrix.reduce((widest, row) => Math.max(widest, row.length), 0) - columnCodes.length,
    ),
  };

  return rejected.length > 0 ? { targets: [], rejected, clipped } : { targets, rejected, clipped };
}
