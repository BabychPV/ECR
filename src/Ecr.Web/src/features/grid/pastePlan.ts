import type { TableSliceDto } from '@/api/types';
import { isTextColumnType } from './cellValue';
import { planPaste, type PasteRejection } from './clipboard';
import { coerce, valueOf } from './edits';
import { readCopiedEntries, type ListNames } from './listClipboard';
import { pastedIdentifier, type ReadCell } from './pastedIdentifier';
import { guardOf } from './permissions';
import { roundToScale, type RoundedCell } from './rounding';
import { parseClipboard } from './tsvClipboard';
import type { PendingEdit } from './useCellPatch';

/** What a paste would write; the grid itself asks for a confirmation or a reason, and saves. */
export interface PlannedPaste {
  /** Cells that must not be written: there is one - nothing is pasted. */
  readonly rejected: PasteRejection[];
  readonly edits: PendingEdit[];
  readonly rounded: RoundedCell[];
  /** Rows and columns of the buffer that did not fit in the table. */
  readonly clipped: { readonly rows: number; readonly columns: number };
}

/**
 * Lays the buffer text out over the table.
 *
 * ⚠ Loaded apart from the grid (chunk budget): `DocumentGrid` loads it when it mounts, so a paste finds it ready.
 */
export function planPastedCells(
  data: TableSliceDto,
  text: string,
  /** The cell of the first value: indexes of rows and columns of the DATA. */
  anchor: { rowIndex: number; columnIndex: number },
  /** What list cells are looked up in. */
  lists: ListNames,
  /** Which entries were copied, when the block is from one of our tables (`CopiedEntriesType`). */
  copied: string = '',
): PlannedPaste {
  // ⛔ U1: an ambiguous number (`1,234` in en) is rejected only in numeric
  // columns (`clipboard.ts`, `readNumber`); in a text one it is just text.
  const numericCodes = new Set(
    data.columns
      .filter((column) => column.dataType === 'Decimal' || column.dataType === 'Int')
      .map((column) => column.code),
  );

  const byCode = new Map(data.columns.map((column) => [column.code, column]));
  const copiedId = readCopiedEntries(copied);
  const readers = new Map<string, (text: string, copiedId?: number | null) => ReadCell>();
  const readerOf = (code: string): ((text: string, copiedId?: number | null) => ReadCell) => {
    const known = readers.get(code);
    if (known !== undefined) return known;
    const reader = pastedIdentifier(byCode.get(code), lists);
    readers.set(code, reader);

    return reader;
  };

  const plan = planPaste(
    parseClipboard(text),
    data.rows.map((row) => row.rowKey),
    data.columns.map((column) => column.code),
    anchor,
    guardOf(data),
    (code) => numericCodes.has(code),
    undefined,
    (value, code, row, column) => readerOf(code)(value, copiedId?.(row, column)),
  );

  if (plan.rejected.length > 0) return { rejected: plan.rejected, edits: [], rounded: [], clipped: plan.clipped };

  const versions = new Map(data.rows.map((row) => [row.rowKey, row.rowVersion]));

  // ⛔ Rounding is done HERE, before sending (FR-9.16c, D-116). The server
  // rounds nothing: an extra digit in manual input is the author's mistake, and
  // in an Excel sheet it is the norm of the source. The mark is placed only on cells whose
  // value really changed.
  const rounded: RoundedCell[] = [];

  const edits: PendingEdit[] = plan.targets.map((target) => {
    const column = byCode.get(target.columnCode);
    const value = coerce(target.value, column?.dataType);

    if (column !== undefined) {
      // ⛔ The RAW buffer text goes here, not a `coerce`d number:
      // `Number(text)` would already have lost the digits, of which `decimal(25,16)` has
      // exactly sixteen (`rounding.ts`).
      const fixed = roundToScale(target.value, column);

      if (fixed !== null) {
        // ✎ 2026-09-21: debt closed. Here stood `const applied =
        // Number(fixed)` with the explanation "the server does not yet
        // accept decimal as a string" — i.e. the whole string path of rounding ended
        // with a return to `double` one step before the network, and the sixteenth
        // digit vanished exactly on the main input path. After `e470777a`
        // the server accepts `decimal` as a string, and `PatchCell.value` is `unknown`,
        // so the string goes as is: what is shown to the operator in the
        // "rounded" list and what is in the request body is one and the same
        // text.
        rounded.push({
          rowKey: target.rowKey,
          columnCode: target.columnCode,
          original: target.value,
          applied: fixed,
        });

        return {
          rowKey: target.rowKey,
          columnCode: target.columnCode,
          value: fixed,
          isEmpty: false,
          baseVersion: versions.get(target.rowKey) ?? null,
          shownVersion: data.templateVersionId,
          // ⚠ `G1-05`, L8-20: what the person saw in the cache — this is how someone else's edit is recognised.
          before: valueOf(data, target.rowKey, target.columnCode),
          // ⛔ X2-03: as in `captureEdit` — compare a text column verbatim (`G1-06`).
          ...(isTextColumnType(column.dataType) ? { text: true } : {}),
        };
      }
    }

    return {
      rowKey: target.rowKey,
      columnCode: target.columnCode,
      value,
      isEmpty: false,
      baseVersion: versions.get(target.rowKey) ?? null,
      shownVersion: data.templateVersionId,
      before: valueOf(data, target.rowKey, target.columnCode),
      // ⛔ X2-03: without the mark `0012` and `12` are the same number for the "sent" confirmation.
      ...(isTextColumnType(column?.dataType) ? { text: true } : {}),
    };
  });

  return { rejected: [], edits, rounded, clipped: plan.clipped };
}
