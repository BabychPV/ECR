import { emptyDraftColumn, type DraftColumn } from './ops';

/*
 * CSV file header for the "Columns" step of the "Add a table" wizard (Permits, PM-08c).
 *
 * ⛔ CSV only. The repository has no dependency for reading `.xlsx` (`package.json`: no `xlsx`,
 * no `exceljs`, no `papaparse`), and adding one from this task is forbidden. An Excel workbook is saved
 * as CSV with one menu item; the wizard reads exactly such a file and says so in its caption.
 */

/** Parsed start of a file: the header and a few rows for guessing types. */
export interface CsvPreview {
  readonly headers: readonly string[];
  readonly sample: readonly (readonly string[])[];
}

const Delimiters = [',', ';', '\t'] as const;

/** Delimiter by the first line: the most frequent outside quotes (comma, semicolon, tab). */
function detectDelimiter(text: string): string {
  const firstLine = text.split(/\r?\n/, 1)[0] ?? '';
  const counts = new Map<string, number>(Delimiters.map((d) => [d, 0]));
  let quoted = false;

  for (const char of firstLine) {
    if (char === '"') quoted = !quoted;
    else if (!quoted && counts.has(char)) counts.set(char, (counts.get(char) ?? 0) + 1);
  }

  let best: string = ',';
  let bestCount = 0;
  for (const [delimiter, count] of counts) {
    if (count > bestCount) {
      best = delimiter;
      bestCount = count;
    }
  }

  return best;
}

/** CSV rows per RFC 4180: quotes, doubled quotes, line breaks inside a cell. */
function parseRecords(text: string, delimiter: string, maxRecords: number): string[][] {
  const records: string[][] = [];
  let record: string[] = [];
  let cell = '';
  let quoted = false;

  const endCell = (): void => {
    record.push(cell);
    cell = '';
  };
  const endRecord = (): void => {
    endCell();
    if (record.some((value) => value.trim().length > 0)) records.push(record);
    record = [];
  };

  for (let i = 0; i < text.length && records.length < maxRecords; i += 1) {
    const char = text.charAt(i);

    if (quoted) {
      if (char === '"' && text.charAt(i + 1) === '"') {
        cell += '"';
        i += 1;
      } else if (char === '"') {
        quoted = false;
      } else {
        cell += char;
      }
    } else if (char === '"') {
      quoted = true;
    } else if (char === delimiter) {
      endCell();
    } else if (char === '\n') {
      endRecord();
    } else if (char !== '\r') {
      cell += char;
    }
  }

  if (records.length < maxRecords && (cell.length > 0 || record.length > 0)) endRecord();

  return records;
}

/**
 * The header and up to five data rows.
 *
 * ⚠ Empty cells at the end of the header are dropped (Excel saves extra delimiters), empty ones
 * in the middle stay — the wizard shows them as columns without a name, and the step will not pass until they
 * are named or removed.
 */
export function parseCsvPreview(rawText: string): CsvPreview {
  const text = rawText.replace(/^﻿/, '');
  const records = parseRecords(text, detectDelimiter(text), 6);
  const header = records[0] ?? [];

  let end = header.length;
  while (end > 0 && (header[end - 1] ?? '').trim().length === 0) end -= 1;

  return {
    headers: header.slice(0, end).map((value) => value.trim()),
    sample: records.slice(1),
  };
}

const NumberPattern = /^[+-]?\d+([.,]\d+)?$/;
const DatePattern = /^(\d{4}-\d{2}-\d{2}|\d{1,2}[./]\d{1,2}[./]\d{4})/;
const BoolPattern = /^(true|false|yes|no)$/i;

/**
 * Column type by several values: all numbers — `Decimal`, all dates — `Date`, all yes/no — `Bool`.
 *
 * ⚠ With no values or mixed ones — `String`: a wrongly guessed narrower type is worse than text, which
 * the person narrows themselves at the step (the banner asks to check the types).
 */
export function guessKind(values: readonly string[]): string {
  const filled = values.map((v) => v.trim().replace(/\s/g, '')).filter((v) => v.length > 0);
  if (filled.length === 0) return 'String';
  if (filled.every((v) => NumberPattern.test(v))) return 'Decimal';
  if (filled.every((v) => DatePattern.test(v))) return 'Date';
  if (filled.every((v) => BoolPattern.test(v))) return 'Bool';

  return 'String';
}

/** Columns from the header: the first is the key and required (as in the mockup), types guessed. */
export function draftColumnsFromCsv(preview: CsvPreview): DraftColumn[] {
  return preview.headers.map((header, index) =>
    emptyDraftColumn({
      name: header,
      dataType: guessKind(preview.sample.map((row) => row[index] ?? '')),
      key: index === 0,
      required: index === 0,
    }),
  );
}
