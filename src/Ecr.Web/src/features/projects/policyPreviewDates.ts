import { zoneClock } from '@/shared/siteMoment';

/*
 * ✎ Приймання 08.11, рядок f5 («policy with a date preview»): дати, які дасть політика, — ЖИВЦЕМ, поки адміністратор
 * міняє зсуви, без запиту на сервер.
 *
 * ⛔ Правило — рівно серверне, `Period.RecomputeBoundaries` (Ecr.Domain/Entities/Documents/Period.cs):
 *   ComputedOpenAt  = опівніч (PeriodStart + OpenOffsetDays)      у поясі майданчика;
 *   ComputedGraceAt = опівніч (PeriodEnd   + GraceOffsetDays)     — з цієї миті правка позначається пізньою;
 *   ComputedCloseAt = опівніч (PeriodEnd   + HardCloseOffsetDays) — з цієї миті місяць закрито.
 * Вікно року — `YearGraceWindow.For` (Ecr.Domain/Services/PeriodStateCalculator.cs): останній день правок —
 * `Project.PeriodEnd + max(0, YearGraceOffsetDays)` включно.
 *
 * ⚠ Кожна межа — ОПІВНІЧ КАЛЕНДАРНОЇ ДАТИ в поясі майданчика, тож на екрані вона — сама ця дата. Тому тут рахуються
 * лише дати (`yyyy-MM-dd`, арифметика в UTC без переходів часу), а пояс потрібен один раз — щоб прочитати дату
 * початку першого періоду з `startsAt`. Показ — `formatDate` з `timeZone: 'UTC'` над тією самою датою: та сама
 * дата, що й «Locked since …» на вкладці Periods (`siteMomentText`, пояс майданчика).
 */

/** Чотири зсуви політики (чернетка в діалозі або збережена політика). */
export interface PolicyOffsets {
  readonly openOffsetDays: number;
  readonly graceOffsetDays: number;
  readonly hardCloseOffsetDays: number;
  readonly yearGraceOffsetDays: number;
}

/** Період для прев'ю: ключ і календарні межі (`yyyy-MM-dd`, обидві включно). */
export interface PreviewPeriod {
  readonly periodKey: number;
  readonly periodStart: string;
  readonly periodEnd: string;
}

/** Дати однієї політики для одного періоду (`yyyy-MM-dd` за майданчиком). */
export interface PreviewDates {
  readonly periodKey: number;
  /** Відкривається (стан Open) — `PeriodStart + OpenOffsetDays`. */
  readonly opensOn: string;
  /** Правки позначаються пізніми (стан Grace) — `PeriodEnd + GraceOffsetDays`. */
  readonly lateFrom: string;
  /** Закривається (стан Closed) — `PeriodEnd + HardCloseOffsetDays`. */
  readonly locksOn: string;
}

const IsoDate = /^(\d{4})-(\d{2})-(\d{2})/u;

function pad(part: number, width: number): string {
  return String(part).padStart(width, '0');
}

function toIso(at: Date): string {
  return `${pad(at.getUTCFullYear(), 4)}-${pad(at.getUTCMonth() + 1, 2)}-${pad(at.getUTCDate(), 2)}`;
}

/** Опівніч UTC дати `yyyy-MM-dd`; `null` — не дата. */
export function utcMidnight(isoDate: string): Date | null {
  const parts = IsoDate.exec(isoDate);
  if (parts === null) return null;

  return new Date(Date.UTC(Number(parts[1]), Number(parts[2]) - 1, Number(parts[3])));
}

/** `DateOnly.AddDays`: календарна дата плюс `days` діб; не дата — як є. */
export function addDays(isoDate: string, days: number): string {
  const at = utcMidnight(isoDate);
  if (at === null) return isoDate;

  at.setUTCDate(at.getUTCDate() + Math.trunc(days));

  return toIso(at);
}

/** Момент із сервера → календарна дата майданчика (`yyyy-MM-dd`); спершу дата з самого рядка зі зсувом. */
export function siteDateOf(value: string, timeZoneId: string): string | null {
  // Зсув у рядку — пояс, яким межу порахував сервер (як у `siteMomentText`): дата — його настінна.
  if (/T\d{2}:\d{2}(?::\d{2}(?:\.\d+)?)?[+-]\d{2}:\d{2}$/u.test(value)) return IsoDate.exec(value)?.[0] ?? null;

  const at = Date.parse(value);
  if (Number.isNaN(at)) return null;

  const parts = Object.fromEntries(zoneClock(timeZoneId).formatToParts(new Date(at)).map((p) => [p.type, p.value]));
  return `${parts.year ?? ''}-${parts.month ?? ''}-${parts.day ?? ''}`;
}

/** Дати політики для періоду — `Period.RecomputeBoundaries`. */
export function policyDates(period: PreviewPeriod, offsets: PolicyOffsets): PreviewDates {
  return {
    periodKey: period.periodKey,
    opensOn: addDays(period.periodStart, offsets.openOffsetDays),
    lateFrom: addDays(period.periodEnd, offsets.graceOffsetDays),
    locksOn: addDays(period.periodEnd, offsets.hardCloseOffsetDays),
  };
}
