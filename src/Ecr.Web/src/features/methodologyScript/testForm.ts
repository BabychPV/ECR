import { normalizeDecimal } from '@/shared/format/decimal';
import {
  DefaultTolerance,
  serializeTestCase,
  type TestCaseForm,
  type TestCaseJson,
  type TestExpectedValue,
  type TestInputField,
} from './testCases';

/**
 * Helpers of the structured test form (no UI): code, field values, validation
 * before saving. Serialization into `inputJson`/`expectedJson` is in `testCases.ts`.
 */

/** Test code: Latin letters, digits, underscore; starting with a letter (like `EcrCode` on the server). */
export const TestCodePattern = /^[A-Za-z][A-Za-z0-9_]*$/;

export type TestFormIssue =
  | 'codeMissing'
  | 'codeInvalid'
  | 'codeDuplicate'
  | 'periodMissing'
  | 'noExpected'
  | 'expectedNotNumber'
  | 'toleranceInvalid';

/** Expectation row in the form: the value is text while the person types. */
export interface ExpectedRow {
  readonly output: string;
  readonly substanceEntryId: number | null;
  readonly text: string;
}

/** Next free code `TEST_<n>`. */
export function suggestTestCode(existing: readonly string[]): string {
  const taken = new Set(existing.map((code) => code.toUpperCase()));
  for (let n = existing.length + 1; ; n++) {
    const code = `TEST_${String(n)}`;
    if (!taken.has(code)) return code;
  }
}

/** Empty form for a new test. */
export function emptyTestForm(periodKey: number | null): TestCaseForm {
  return {
    period: periodKey ?? 0,
    documentId: null,
    tableInstanceId: null,
    rowKey: null,
    inputs: [],
    expected: [],
    tolerance: DefaultTolerance,
  };
}

/** Field text → value: empty means "none", a number (comma or dot) a number, otherwise a string. */
export function parseValueText(text: string): number | string | null {
  const trimmed = text.trim();
  if (trimmed === '') return null;
  if (/^[+-]?(?:\d+(?:[.,]\d+)?|[.,]\d+)(?:[eE][+-]?\d+)?$/.test(trimmed)) {
    const number = Number(trimmed.replace(',', '.'));
    if (Number.isFinite(number)) return number;
  }
  return trimmed;
}

/** Field value → text in the cell. */
export function valueText(value: number | string | null): string {
  return value === null ? '' : String(value);
}

/** Form expectations → rows with value text. */
export function expectedRowsOf(expected: readonly TestExpectedValue[]): ExpectedRow[] {
  return expected.map((item) => ({
    output: item.output,
    substanceEntryId: item.substanceEntryId ?? null,
    text: String(item.value),
  }));
}

/** Expectation text → number; `null` means not a number. */
export function parseExpectedText(text: string): number | null {
  const value = parseValueText(text);
  return typeof value === 'number' ? value : null;
}

/** Expectation rows → form values (rows without an output or with non-numeric text are skipped). */
export function expectedFromRows(rows: readonly ExpectedRow[]): TestExpectedValue[] {
  const result: TestExpectedValue[] = [];
  for (const row of rows) {
    const output = row.output.trim();
    const value = parseExpectedText(row.text);
    if (output === '' || value === null) continue;

    result.push(
      row.substanceEntryId === null
        ? { output, value }
        : { output, substanceEntryId: row.substanceEntryId, value },
    );
  }
  return result;
}

/** Inputs without a value do not enter the test: an empty field means "not set", not zero. */
export function filledInputs(inputs: readonly TestInputField[]): TestInputField[] {
  return inputs.filter((input) => input.name.trim() !== '' && input.value !== null);
}

/** What is wrong with the form; an empty list means it can be saved. */
export function validateTestForm(args: {
  readonly code: string;
  readonly isNew: boolean;
  readonly existingCodes: readonly string[];
  readonly period: number;
  readonly expectedRows: readonly ExpectedRow[];
  readonly tolerance: string;
}): TestFormIssue[] {
  const issues: TestFormIssue[] = [];
  const code = args.code.trim();

  if (code === '') issues.push('codeMissing');
  else if (!TestCodePattern.test(code)) issues.push('codeInvalid');
  else if (args.isNew && args.existingCodes.some((existing) => existing.toLowerCase() === code.toLowerCase())) {
    issues.push('codeDuplicate');
  }

  if (!(args.period > 0)) issues.push('periodMissing');

  const filled = args.expectedRows.filter((row) => row.output.trim() !== '');
  if (filled.length === 0) issues.push('noExpected');
  else if (filled.some((row) => parseExpectedText(row.text) === null)) issues.push('expectedNotNumber');

  if (normalizeDecimal(args.tolerance) === null) issues.push('toleranceInvalid');

  return issues;
}

/** Form → test fields for `PUT …/tests/{code}`. */
export function testFormToJson(form: TestCaseForm, expectedRows: readonly ExpectedRow[]): TestCaseJson {
  const saved = serializeTestCase({
    ...form,
    inputs: filledInputs(form.inputs),
    expected: expectedFromRows(expectedRows),
  });

  return { ...saved, tolerance: normalizeDecimal(form.tolerance) ?? form.tolerance.trim() };
}
