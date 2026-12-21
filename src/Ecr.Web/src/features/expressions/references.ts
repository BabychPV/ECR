import type { TemplateStructureDto } from '@/api/types';
import type { LocalizedText } from '@/shared/i18n/localized';

/**
 * References to the template structure in square brackets (`02b` §3.1):
 * `[Sheet].[Table].[Row].[Col]`, `[Table].[Row].[Col]`, `[Row].[Col]`, `[Col]`.
 *
 * ⛔ The role of a segment is determined by POSITION FROM THE END, not from the start — the same way
 * the parser reads it (`Parser.cs`: the last segment is the column, the second to last is the row,
 * then the table, the sheet). Therefore while typing, when the last segment does not exist yet,
 * the role of the previous ones is guessed from the data: `[R1].[` — a row of the current table, so
 * a column comes next; `[FT1].[` — a table, so a row comes next.
 *
 * ⚠ The module is pure: no Monaco and no string catalogue. It is tested without
 * the editor, like `completion.ts`.
 */

/** A table column — what is substituted into the last segment. */
export interface ColumnSymbol {
  readonly code: string;
  readonly name: string;
  readonly dataType: string;
  readonly unit: string | null;
}

/** A table row with a fixed set of rows. */
export interface RowSymbol {
  readonly key: string;
  readonly label: string | null;
}

/** A template table. */
export interface TableSymbol {
  readonly id: number;
  readonly code: string;
  readonly name: string;
  readonly sheetCode: string;
  /** Dynamic rows are addressed by a predicate, not a key (`02b` §3.3 item 3). */
  readonly dynamic: boolean;
  readonly columns: readonly ColumnSymbol[];
  readonly rows: readonly RowSymbol[];
}

/** A template sheet. */
export interface SheetSymbol {
  readonly code: string;
  readonly name: string;
  readonly tables: readonly TableSymbol[];
}

/** Template version structure in a form suitable for hints. */
export interface StructureIndex {
  readonly sheets: readonly SheetSymbol[];
  readonly tables: readonly TableSymbol[];
}

/**
 * Builds the hint index from the version structure (`GET …/structure`).
 *
 * ⚠ It does not request the structure: the page cache already holds it
 * (`queryKeys.templates.version`). A server round trip for every `[` would mean
 * that the list appears over the network — after the code has already been typed by hand.
 *
 * @param dto Version structure.
 * @param label How to show the localized name (in the user's language).
 */
export function indexStructure(
  dto: TemplateStructureDto,
  label: (text: LocalizedText | null | undefined) => string,
): StructureIndex {
  const sheets: SheetSymbol[] = [...dto.sheets]
    .sort((a, b) => a.ordinal - b.ordinal)
    .map((sheet) => ({
      code: sheet.code,
      name: label(sheet.nameL10n),
      tables: [...sheet.tables]
        .sort((a, b) => a.ordinal - b.ordinal)
        .map((table) => ({
          id: table.id,
          code: table.code,
          name: label(table.nameL10n),
          sheetCode: sheet.code,
          dynamic: table.rowMode === 'Dynamic',
          columns: [...table.columns]
            .sort((a, b) => a.ordinal - b.ordinal)
            .map((column) => ({
              code: column.code,
              name: label(column.headerL10n),
              dataType: column.dataType,
              unit: column.unitSymbol,
            })),
          rows: [...table.rows]
            .sort((a, b) => a.ordinal - b.ordinal)
            .map((row) => ({ key: row.rowKey, label: row.label })),
        })),
    }));

  return { sheets, tables: sheets.flatMap((s) => s.tables) };
}

/** An open square bracket under the cursor. */
export interface BracketContext {
  /** Previous segments of the chain — texts without brackets, left to right. */
  readonly segments: readonly string[];
  /** What has already been typed inside the current segment. */
  readonly typed: string;
  /** Offset of the first character inside the current bracket. */
  readonly replaceFrom: number;
  /** Whether `]` stands right after the cursor (placed by auto-closing). */
  readonly closed: boolean;
}

/** What can stand inside a segment while typing: a code, a key, a range, `{Month}`, a period shift. */
const SegmentText = /^[\w\-{}:+]*$/;

/**
 * Finds the reference segment currently being typed.
 *
 * @returns `null` — the cursor is not inside `[...]` (or is inside a predicate
 * `[WHERE …]`, where an expression is written, not a code).
 */
export function bracketAt(text: string, offset: number): BracketContext | null {
  const end = Math.max(0, Math.min(offset, text.length));
  const open = unmatchedOpen(text, end);
  if (open < 0) return null;

  const typed = text.slice(open + 1, end);
  if (!SegmentText.test(typed)) return null;

  return {
    segments: segmentsBefore(text, open),
    typed,
    replaceFrom: open + 1,
    closed: text[end] === ']',
  };
}

/**
 * The segment the position is inside — whole, on both sides of the cursor.
 *
 * ⚠ Needed for hover: there the cursor may stand in the middle of a code.
 */
export function segmentAround(
  text: string,
  offset: number,
): { readonly segments: readonly string[]; readonly text: string; readonly from: number; readonly to: number } | null {
  const context = bracketAt(text, offset);
  if (context === null) return null;

  const close = text.indexOf(']', offset);
  if (close < 0) return null;

  const whole = text.slice(context.replaceFrom, close);
  if (!SegmentText.test(whole)) return null;

  return { segments: context.segments, text: whole, from: context.replaceFrom, to: close };
}

function unmatchedOpen(text: string, end: number): number {
  let depth = 0;

  for (let i = end - 1; i >= 0; i--) {
    const symbol = text[i];

    if (symbol === ']') depth++;
    else if (symbol === '[') {
      if (depth === 0) return i;
      depth--;
    }
  }

  return -1;
}

/** Previous segments `[a].[b].` before the open bracket at position `open`. */
function segmentsBefore(text: string, open: number): string[] {
  const segments: string[] = [];
  let j = open - 1;

  // ⚠ The language never has more than four segments (`02b` §1); a fifth is no longer a reference.
  while (segments.length < 5 && text[j] === '.' && text[j - 1] === ']') {
    const close = j - 1;
    const start = unmatchedOpen(text, close);
    if (start < 0) break;

    segments.unshift(text.slice(start + 1, close));
    j = start - 1;
  }

  return segments;
}

/** What is expected in the current segment. */
type Slot =
  | { readonly kind: 'first'; readonly table: TableSymbol | undefined }
  | { readonly kind: 'table'; readonly sheet: SheetSymbol }
  | { readonly kind: 'row'; readonly table: TableSymbol }
  | { readonly kind: 'column'; readonly table: TableSymbol }
  | { readonly kind: 'none' };

/**
 * The first segment `[Period]`, `[Period:-1]`, `[Period:#3]` — a period, not part of the address (`02b` §3.2).
 * `#k` (WW-03) — the absolute number of a period of the same year.
 */
const PeriodSegment = /^Period(\s*:\s*([+-]?\d+|#\d+))?$/i;

/**
 * The role of the next segment after `segments`.
 *
 * @param index Structure of the version.
 * @param segments Previous segments.
 * @param currentTableId The table the expression lives in; `undefined` — unknown.
 */
export function slotAfter(
  index: StructureIndex,
  segments: readonly string[],
  currentTableId: number | undefined,
): Slot {
  const current = index.tables.find((t) => t.id === currentTableId);
  const chain = segments.length > 0 && PeriodSegment.test(segments[0] ?? '') ? segments.slice(1) : segments;

  let slot: Slot = { kind: 'first', table: current };

  for (const segment of chain) {
    slot = step(index, slot, segment, current);
    if (slot.kind === 'none') break;
  }

  return slot;
}

function step(
  index: StructureIndex,
  slot: Slot,
  segment: string,
  current: TableSymbol | undefined,
): Slot {
  switch (slot.kind) {
    case 'first': {
      // ⛔ A row of the current table goes FIRST: `[R1].[` in a column formula
      // is the most common form, and a table with the code `R1` must not intercept it.
      if (current !== undefined && isRowSelector(current, segment)) {
        return { kind: 'column', table: current };
      }

      const table = findTable(index, segment, current?.sheetCode);
      if (table !== undefined) return { kind: 'row', table };

      const sheet = index.sheets.find((s) => same(s.code, segment));
      if (sheet !== undefined) return { kind: 'table', sheet };

      return { kind: 'none' };
    }

    case 'table': {
      const table = slot.sheet.tables.find((t) => same(t.code, segment));
      return table === undefined ? { kind: 'none' } : { kind: 'row', table };
    }

    case 'row':
      // ⚠ Any row is accepted: a range `a:b`, a predicate `WHERE …`,
      // a key that is not yet in the draft. Publishing will verify it; the hint
      // only needs to know that a column of this table comes next.
      return { kind: 'column', table: slot.table };

    default:
      return { kind: 'none' };
  }
}

function isRowSelector(table: TableSymbol, segment: string): boolean {
  if (table.rows.some((r) => same(r.key, segment))) return true;

  // A row range and a predicate are also a row, although not a key.
  return segment.includes(':') || /^WHERE\b/i.test(segment);
}

function findTable(
  index: StructureIndex,
  code: string,
  sheetCode: string | undefined,
): TableSymbol | undefined {
  // The same table in the same sheet comes first (`02b` §3.1, `[Main].[…]`).
  return (
    index.tables.find((t) => t.sheetCode === sheetCode && same(t.code, code)) ??
    index.tables.find((t) => same(t.code, code))
  );
}

function same(a: string, b: string): boolean {
  return a.toUpperCase() === b.toUpperCase();
}
