import { normalizeDecimal } from '@/shared/format';

/**
 * Conditional formatting of cells by template rules (`FR-2.7`) — the client
 * rule model and the check "does the rule fire on a value".
 *
 * The server stores the rules in `cfg.ConditionalFormatRule` (`GET/PUT
 * …/template-versions/{id}/conditional-formats`, `D-234`) and computes them itself for
 * the document grid and Excel (`ConditionalFormatEvaluator`, `TableSliceDto.cellFormats`).
 * Here — the editor model and the rule check on a sample value, aligned with the
 * server one: the same operators, bounds inclusive, the first rule
 * that fires wins.
 *
 * ⛔ The semantics are ONE with the server, and the shared fixture checks it
 * `tests/Ecr.TestKit/Fixtures/conditional-format-parity.json` (read by both
 * `conditionalFormatParity.test.ts` and `ConditionalFormatParityTests.cs`):
 * all operators with an operand are numeric, including `eq`/`ne`; a value that is
 * not a number (text — even "5", a date, a boolean) satisfies none of them.
 * "Not equal to 100" for the text "abc" is no reason to colour: the rule is about
 * a number, and there is no number in the cell. Until 2026-10-01 `eq`/`ne` here also compared
 * text, and the panel coloured what the grid and Excel did not.
 *
 * ⚠ The comparison is exact, on canonical decimal strings (`normalizeDecimal`),
 * without `Number`: the server counts in `decimal`, and `double` would diverge from it at
 * the 16th digit.
 */

export type ConditionOperator =
  | 'gt'
  | 'ge'
  | 'lt'
  | 'le'
  | 'eq'
  | 'ne'
  | 'between'
  | 'empty'
  | 'notEmpty';

export const ConditionOperators: readonly ConditionOperator[] = [
  'gt',
  'ge',
  'lt',
  'le',
  'eq',
  'ne',
  'between',
  'empty',
  'notEmpty',
];

export interface ConditionalRule {
  /** The code of the column the rule applies to. */
  readonly columnCode: string;
  readonly operator: ConditionOperator;
  readonly value: string;
  /** The upper bound — only for `between`. */
  readonly valueTo: string;
  /** `#rrggbb` or empty (the theme colour). */
  readonly backgroundHex: string;
  readonly foregroundHex: string;
  readonly isBold: boolean;
}

export function emptyRule(columnCode = ''): ConditionalRule {
  return {
    columnCode,
    operator: 'gt',
    value: '',
    valueTo: '',
    backgroundHex: '',
    foregroundHex: '',
    isBold: false,
  };
}

/** Whether the operator needs a value (and how many). */
export function operandCount(operator: ConditionOperator): 0 | 1 | 2 {
  if (operator === 'empty' || operator === 'notEmpty') return 0;
  return operator === 'between' ? 2 : 1;
}

export type RuleBlocker = 'Column' | 'Value' | 'ValueTo' | 'Color' | 'Style';

/** The operand length limit — `ConditionalFormatRule.MaxOperandLength` on the server. */
export const MaxOperandLength = 64;

const HexColor = /^#[0-9a-fA-F]{6}$/;

/** The largest .NET `decimal` (`decimal.MaxValue`) — the integer part. */
const DecimalMaxInteger = '79228162514264337593543950335';

/**
 * A canonical decimal number as the server parses it (`decimal.TryParse` after
 * replacing the comma with a point); `null` — not a number or does not fit in `decimal`.
 */
function decimalOf(text: string): string | null {
  const normalized = normalizeDecimal(text.replace(/,/g, '.'));
  if (normalized === null) return null;

  const integer = normalized.replace(/^-/, '').split('.')[0] ?? '';
  const fits =
    integer.length < DecimalMaxInteger.length ||
    (integer.length === DecimalMaxInteger.length && integer <= DecimalMaxInteger);

  return fits ? normalized : null;
}

function isOperandNumber(text: string): boolean {
  return text.trim().length <= MaxOperandLength && decimalOf(text) !== null;
}

/** An exact comparison of two canonical decimal strings: negative, 0 or positive. */
function compareDecimal(left: string, right: string): number {
  const negativeLeft = left.startsWith('-');
  const negativeRight = right.startsWith('-');
  if (negativeLeft !== negativeRight) return negativeLeft ? -1 : 1;

  const magnitude = compareMagnitude(left.replace(/^-/, ''), right.replace(/^-/, ''));
  return negativeLeft ? -magnitude : magnitude;
}

function compareMagnitude(left: string, right: string): number {
  const [leftInteger = '', leftFraction = ''] = left.split('.');
  const [rightInteger = '', rightFraction = ''] = right.split('.');

  if (leftInteger.length !== rightInteger.length) return leftInteger.length - rightInteger.length;
  if (leftInteger !== rightInteger) return leftInteger < rightInteger ? -1 : 1;

  const width = Math.max(leftFraction.length, rightFraction.length);
  const a = leftFraction.padEnd(width, '0');
  const b = rightFraction.padEnd(width, '0');
  return a === b ? 0 : a < b ? -1 : 1;
}

/**
 * Why the rule is not complete yet; `null` — complete.
 *
 * ⛔ The same conditions the server checks (`ConditionalFormatRule.Validate`):
 * the operand is a number for EVERY operator with an operand, including "equals"
 * (the server will not accept a text operand — `condFormatOperand`), the colour is
 * exactly `#rrggbb`. A rule the editor called complete cannot get
 * a `422` refusal on save.
 *
 * ⛔ L9-25: and NOTHING beyond the server. `between` with reversed bounds (`5…1`) the server
 * accepts and applies as `1…5` (`ConditionalFormatEvaluator`: `Math.Min`/
 * `Math.Max`; the "between: reversed bounds" vector of the shared fixture). Until then there was
 * its own check "the upper is not less than the lower" here: such a rule, saved earlier or
 * arriving from the server, was considered incomplete by the panel — skipped in the example (while the grid
 * colours it) and blocked "Save" for the WHOLE table set.
 */
export function whyRuleIncomplete(rule: ConditionalRule): RuleBlocker | null {
  if (rule.columnCode.trim().length === 0) return 'Column';

  const count = operandCount(rule.operator);

  if (count >= 1 && !isOperandNumber(rule.value)) return 'Value';

  if (count === 2 && !isOperandNumber(rule.valueTo)) return 'ValueTo';

  for (const hex of [rule.backgroundHex, rule.foregroundHex]) {
    if (hex !== '' && !HexColor.test(hex)) return 'Color';
  }

  if (rule.backgroundHex === '' && rule.foregroundHex === '' && !rule.isBold) return 'Style';

  return null;
}

/**
 * The cell value for a rule — the same expansion as on the server
 * (`CellValueMapping.ToRuleValue`): a number — a decimal string (as the
 * API sends it), everything else (text, date, boolean, a registry element) — `other` with its
 * own text; `null` — the cell is empty.
 */
export type RuleCellValue =
  | { readonly kind: 'number'; readonly value: string }
  | { readonly kind: 'other'; readonly value: string }
  | null;

/**
 * Empty — `null` or text of only spaces, like `string.IsNullOrWhiteSpace`.
 * ⚠ `trim()` in JS also strips U+FEFF, which .NET does not consider whitespace.
 */
function isBlank(value: RuleCellValue): boolean {
  if (value === null) return true;
  return value.kind === 'other' && value.value.trim().length === 0 && !value.value.includes('\uFEFF');
}

/** Whether the rule fires on the cell value — a mirror of `ConditionalFormatEvaluator.Matches`. */
export function ruleMatchesValue(rule: ConditionalRule, cell: RuleCellValue): boolean {
  const empty = isBlank(cell);

  if (rule.operator === 'empty') return empty;
  if (rule.operator === 'notEmpty') return !empty;

  // ⛔ A non-numeric value satisfies NO operator with an operand — `ne` too.
  const value = cell?.kind === 'number' ? normalizeDecimal(cell.value) : null;
  const operand = decimalOf(rule.value);
  if (value === null || operand === null) return false;

  const order = compareDecimal(value, operand);

  switch (rule.operator) {
    case 'gt':
      return order > 0;
    case 'ge':
      return order >= 0;
    case 'lt':
      return order < 0;
    case 'le':
      return order <= 0;
    case 'eq':
      return order === 0;
    case 'ne':
      return order !== 0;
    case 'between': {
      // The bounds are inclusive, and the operand order does not matter, as on the server.
      const upper = decimalOf(rule.valueTo);
      if (upper === null) return false;
      const [low, high] = compareDecimal(operand, upper) <= 0 ? [operand, upper] : [upper, operand];
      return compareDecimal(value, low) >= 0 && compareDecimal(value, high) <= 0;
    }
  }
}

/**
 * A sample value the person entered in the panel: a number — as a number (a comma
 * is allowed, as in the operand), the rest — as text; `null` — empty.
 *
 * ⚠ The column type is not carried by the sample, so the text "5" in a text column here
 * looks like a number; the server does not consider it a number. The grid and Excel take
 * the result only from the server (`TableSliceDto.cellFormats`), so the discrepancy is
 * limited to the sample in the constructor.
 */
export function sampleValue(sample: string | null): RuleCellValue {
  if (sample === null) return null;

  const number = decimalOf(sample);
  return number === null ? { kind: 'other', value: sample } : { kind: 'number', value: number };
}

/** Whether the rule fires on the sample value (`null` — an empty cell). */
export function ruleMatches(rule: ConditionalRule, cell: string | null): boolean {
  return ruleMatchesValue(rule, sampleValue(cell));
}

/**
 * The first complete rule of the column that fires on the value; `null` — none.
 *
 * ⚠ The first, not all together: the rule order is their priority, as in Excel with
 * "stop if true". Mixing the colours of two rules would give a colour
 * nobody set.
 */
export function firstMatchingRule(
  rules: readonly ConditionalRule[],
  columnCode: string,
  cell: string | null,
): ConditionalRule | null {
  return (
    rules.find(
      (rule) => rule.columnCode === columnCode && whyRuleIncomplete(rule) === null && ruleMatches(rule, cell),
    ) ?? null
  );
}

/**
 * The rule shape on the wire (`ConditionalFormatRuleDto`). ⚠ Its own, not from
 * `schema.d.ts`: the module needs only a field description, without a dependency on the contract.
 */
export interface ConditionalRuleWire {
  readonly columnCode: string;
  readonly operator: string;
  readonly value?: string | null;
  readonly valueTo?: string | null;
  readonly backgroundHex?: string | null;
  readonly foregroundHex?: string | null;
  readonly isBold: boolean;
}

function isOperator(value: string): value is ConditionOperator {
  return (ConditionOperators as readonly string[]).includes(value);
}

/**
 * The rule scope fields (CELL-STYLE L6): table, rows, source column ("row status"), stroke. The column
 * editor cannot show and save them without loss.
 */
export interface ScopedWireFields {
  readonly scope?: string | null;
  readonly tableCode?: string | null;
  readonly rowKeys?: readonly string[] | null;
  readonly refColumnCode?: string | null;
  readonly pattern?: string | null;
}

/** Whether the rule goes beyond the column form (scope, table, rows, "all columns", stroke). */
export function isScopedWire(wire: ConditionalRuleWire & ScopedWireFields): boolean {
  return (
    (wire.scope ?? 'column') !== 'column' ||
    (wire.tableCode ?? null) !== null ||
    (wire.rowKeys ?? null) !== null ||
    (wire.refColumnCode ?? null) !== null ||
    (wire.pattern ?? null) !== null ||
    wire.columnCode === '*'
  );
}

/**
 * A rule from the server response. `null` in the fields — empty (theme colour, no
 * operand). An unknown operator — `null`: the server will not store it
 * (`ECR-CFG-0422`), and the client cannot guess what it meant.
 *
 * ⛔ L6: a rule with a scope (`isScopedWire`) is `null` too. Otherwise the editor would read it as an ordinary column one,
 * saving (`PUT` replaces the set entirely) would send it without the scope — and a rule "only rows 7a/8" would colour
 * the whole column in all tables. `null` here means "not mine": the panel returns such rules to the server as they were
 * (`seedOf` → `others`), the preview does not draw them.
 */
export function ruleFromWire(wire: ConditionalRuleWire & ScopedWireFields): ConditionalRule | null {
  if (!isOperator(wire.operator) || isScopedWire(wire)) return null;

  return {
    columnCode: wire.columnCode,
    operator: wire.operator,
    value: wire.value ?? '',
    valueTo: wire.valueTo ?? '',
    backgroundHex: wire.backgroundHex ?? '',
    foregroundHex: wire.foregroundHex ?? '',
    isBold: wire.isBold,
  };
}

/**
 * A rule for `PUT`. Empty fields — `null`; an operand the operator does not take
 * (`valueTo` outside `between`, any for `empty`) is not sent: the server
 * would reject the extra (`condFormatOperand`), and the person no longer sees it.
 */
export function ruleToWire(rule: ConditionalRule): Required<ConditionalRuleWire> {
  const count = operandCount(rule.operator);
  const blank = (text: string): string | null => (text.trim().length === 0 ? null : text.trim());

  return {
    columnCode: rule.columnCode,
    operator: rule.operator,
    value: count >= 1 ? blank(rule.value) : null,
    valueTo: count === 2 ? blank(rule.valueTo) : null,
    backgroundHex: blank(rule.backgroundHex),
    foregroundHex: blank(rule.foregroundHex),
    isBold: rule.isBold,
  };
}
