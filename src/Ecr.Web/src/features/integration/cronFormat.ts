/**
 * Cron expression check BEFORE saving (Quartz format, `CronExpression`).
 *
 * ⛔ The authoritative check is the server's (`ListCollectionSchedulesHandler
 * .RequireValidCron` → `QuartzJobScheduler.IsValidCron`). This one only keeps the
 * form from promising a save that the server would reject anyway: the button is
 * unavailable, and the reason is visible before the click.
 *
 * ⚠ The direction of the error is chosen deliberately: STRICTER than Quartz, never looser.
 * Each rule below is checked against `Quartz.CronExpression.ValidateExpression`
 * 3.13.1 (the version in `Directory.Packages.props`) on a set of ~130
 * expressions. Quartz also accepts odd forms — `1,` (an empty list element),
 * `*\/0`, `FEBR`, an eighth junk field, `6L-7`, `1-5W`; the form rejects them, because
 * promising what we have not checked costs more than asking for the canonical form.
 * We may reject a valid one; letting an invalid one through — we may not.
 */

/** Length limit — `CollectionSchedule.MaxCronLength`. */
export const MaxCronLength = 100;

/** Refusal reason: a catalog key and parameters for `t()`. */
export interface CronProblem {
  readonly key: string;
  readonly params?: Record<string, string | number>;
}

interface FieldSpec {
  readonly min: number;
  readonly max: number;
  /** The largest step `/n` that Quartz still accepts (`Increment > N`). */
  readonly maxStep: number;
  readonly names?: readonly string[];
}

const Months = ['JAN', 'FEB', 'MAR', 'APR', 'MAY', 'JUN', 'JUL', 'AUG', 'SEP', 'OCT', 'NOV', 'DEC'];
const Days = ['SUN', 'MON', 'TUE', 'WED', 'THU', 'FRI', 'SAT'];

const Seconds: FieldSpec = { min: 0, max: 59, maxStep: 59 };
const Minutes: FieldSpec = { min: 0, max: 59, maxStep: 59 };
const Hours: FieldSpec = { min: 0, max: 23, maxStep: 23 };
const DayOfMonth: FieldSpec = { min: 1, max: 31, maxStep: 31 };
const Month: FieldSpec = { min: 1, max: 12, maxStep: 12, names: Months };
const DayOfWeek: FieldSpec = { min: 1, max: 7, maxStep: 7, names: Days };

/*
 * ⚠ Years 1970–2099 — narrower than Quartz accepts (it lets 1969 and 2300 through):
 * this is the documented range of the format, and a wider one gives nothing here.
 */
const Year: FieldSpec = { min: 1970, max: 2099, maxStep: 99 };

const Specs = [Seconds, Minutes, Hours, DayOfMonth, Month, DayOfWeek, Year] as const;

const DomIndex = 3;
const DowIndex = 5;

/** A field value: a number in range or a name (`JAN`, `MON`). `null` — neither. */
function valueOf(token: string, spec: FieldSpec): number | null {
  if (/^\d{1,4}$/.test(token)) {
    const n = Number(token);

    return n >= spec.min && n <= spec.max ? n : null;
  }

  const index = spec.names?.indexOf(token) ?? -1;

  return index < 0 ? null : index + spec.min;
}

function isNumber(token: string): boolean {
  return /^\d{1,4}$/.test(token);
}

/**
 * One list element: `*`, `n`, `a-b`, each with an optional `/step`.
 *
 * ⚠ A range `a-b` with `a > b` is allowed (`22-2` hours, `DEC-JAN`) — Quartz
 * understands it as crossing the boundary. The exception is year: there `Start year must be
 * less than stop year`.
 *
 * ⚠ A range with a name and a number (`JAN-12`, `MON-2`) is rejected by Quartz; a name with
 * a step is not checked — so it is rejected too.
 */
function isValidItem(item: string, spec: FieldSpec, isYear: boolean): boolean {
  const [base = '', step, extra] = item.split('/');

  if (extra !== undefined) return false;

  if (step !== undefined) {
    if (!isNumber(step)) return false;

    const n = Number(step);

    if (n < 1 || n > spec.maxStep) return false;
  }

  if (base === '*') return true;

  const [from = '', to, tail] = base.split('-');

  if (tail !== undefined) return false;

  if (to === undefined) {
    if (step !== undefined && !isNumber(from)) return false;

    return valueOf(from, spec) !== null;
  }

  // Both ends are of one kind: either numbers or names.
  if (isNumber(from) !== isNumber(to)) return false;
  if (step !== undefined && !isNumber(from)) return false;

  const a = valueOf(from, spec);
  const b = valueOf(to, spec);

  if (a === null || b === null) return false;

  return isYear ? a < b : true;
}

function isValidList(field: string, spec: FieldSpec, isYear = false): boolean {
  return field.split(',').every((item) => item.length > 0 && isValidItem(item, spec, isYear));
}

/**
 * Special day-of-month forms — only as a WHOLE field: `L`, `L-n` (n ≤ 30), `LW`,
 * `nW`. In a list with other days Quartz does not support `L`, and `W` in a list is
 * not checked.
 */
function isValidDayOfMonth(field: string): boolean {
  if (field === 'L' || field === 'LW') return true;

  const offset = /^L-(\d{1,2})$/.exec(field);
  if (offset !== null) return Number(offset[1]) <= 30;

  const weekday = /^(\d{1,2})W$/.exec(field);
  if (weekday !== null) return valueOf(weekday[1] ?? '', DayOfMonth) !== null;

  return isValidList(field, DayOfMonth);
}

/**
 * Special day-of-week forms — only as a WHOLE field: `L`, `nL`, `n#k` (k 1–5), where
 * `n` is a number 1–7 or a name. Several "n-th" days and `L` alongside other days
 * are not supported by Quartz.
 */
function isValidDayOfWeek(field: string): boolean {
  if (field === 'L') return true;

  const last = /^([A-Z]{3}|\d)L$/.exec(field);
  if (last !== null) return valueOf(last[1] ?? '', DayOfWeek) !== null;

  const nth = /^([A-Z]{3}|\d)#(\d)$/.exec(field);
  if (nth !== null) {
    const k = Number(nth[2]);

    return valueOf(nth[1] ?? '', DayOfWeek) !== null && k >= 1 && k <= 5;
  }

  return isValidList(field, DayOfWeek);
}

function isValidField(index: number, field: string): boolean {
  if (index === DomIndex) return isValidDayOfMonth(field);
  if (index === DowIndex) return isValidDayOfWeek(field);

  const spec = Specs[index];

  return spec !== undefined && isValidList(field, spec, index === 6);
}

/**
 * Checks an expression; `null` — the expression is acceptable, otherwise — the reason.
 *
 * ⚠ The order of checks is the same as on the server: first length, then
 * syntax. The reason is the FIRST one found, with the field number: "something is wrong" does not
 * hint at what to fix.
 */
export function checkCron(input: string): CronProblem | null {
  const text = input.trim();

  if (text.length === 0) return { key: 'schedule.cronEmpty' };

  if (text.length > MaxCronLength) {
    return { key: 'schedule.cronTooLong', params: { max: MaxCronLength } };
  }

  // Quartz is case-insensitive: `mon-fri` is the same as `MON-FRI`.
  const fields = text.toUpperCase().split(/\s+/);

  if (fields.length < 6 || fields.length > 7) {
    return { key: 'schedule.cronFieldCount', params: { count: fields.length } };
  }

  // ⛔ Exactly one of the day fields is `?`. Both concrete — "not implemented" in
  // Quartz; both `?` — also a refusal.
  const domAsked = fields[DomIndex] === '?';
  const dowAsked = fields[DowIndex] === '?';

  if (domAsked === dowAsked) return { key: 'schedule.cronDayQuestion' };

  for (const [index, field] of fields.entries()) {
    if ((index === DomIndex && domAsked) || (index === DowIndex && dowAsked)) continue;

    if (!isValidField(index, field)) {
      return {
        key: 'schedule.cronField',
        params: { position: index + 1, value: text.split(/\s+/)[index] ?? field },
      };
    }
  }

  return null;
}
