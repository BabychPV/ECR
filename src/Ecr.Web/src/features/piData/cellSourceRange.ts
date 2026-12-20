import type { CellSourceItem, RawWindow } from './api';

/*
 * ✎ D-603 step 9: pure functions of «Where this value comes from» — binding span label, bounds of an arbitrary range and the link
 * to «PI data». Separate from components (fast refresh) and dependency-free — in the same lazy `piData` chunk.
 */

/** Longest arbitrary range, in days — the server ceiling (`CellSourceHandler.MaxRangeDays`). */
export const MaxRangeDays = 366;

const Day = 24 * 60 * 60 * 1000;

/**
 * «PI data» for a source tag. Only the parameters the page reads from the address: `entity`, `tag` and, if
 * `range` is passed, `from`/`to` (UTC dates `yyyy-MM-dd`, `to` INCLUSIVE, as in the range fields; ✎ D-603 tail B), so the page
 * opens on the same span. ⛔ The path is literal: the feature does not import `app/routes`.
 */
export function piDataHref(
  source: Pick<CellSourceItem, 'sourceEntityId' | 'sourcePath'>,
  range?: RawWindow | null,
): string {
  const query = new URLSearchParams({ entity: String(source.sourceEntityId), tag: source.sourcePath });
  const from = range == null ? '' : dateOf(range.fromUtc, false);
  const to = range == null ? '' : dateOf(range.toUtc, true);
  if (from !== '' && to !== '') {
    query.set('from', from);
    query.set('to', to);
  }

  return `/admin/pi-data?${query.toString()}`;
}

const IsoDate = /^\d{4}-\d{2}-\d{2}$/;

/**
 * Range from the «PI data» address (`from`/`to` — `yyyy-MM-dd` dates, `to` inclusive); `null` — no parameter, the date is not
 * ISO, the order is reversed or longer than {@link MaxRangeDays} (then the page stays on the preset).
 */
export function rangeOfUrl(from: string | null, to: string | null): RawWindow | null {
  if (from === null || to === null || !IsoDate.test(from) || !IsoDate.test(to)) return null;

  return rangeOfDates(from, to);
}

/**
 * Range bounds from dates (UTC): `to` is the last day INCLUSIVE, so the end is the next midnight. `null` — no date,
 * reversed order or longer than {@link MaxRangeDays}.
 */
export function rangeOfDates(from: string, to: string): RawWindow | null {
  const start = Date.parse(`${from}T00:00:00Z`);
  const end = Date.parse(`${to}T00:00:00Z`) + Day;
  if (Number.isNaN(start) || Number.isNaN(end) || end <= start || end - start > MaxRangeDays * Day) return null;

  return { fromUtc: new Date(start).toISOString(), toUtc: new Date(end).toISOString() };
}

/** Date (UTC) of a moment for the date field; for an exclusive end — the day before it. */
export function dateOf(iso: string, exclusiveEnd: boolean): string {
  const ms = Date.parse(iso) - (exclusiveEnd ? 1 : 0);

  return Number.isNaN(ms) ? '' : new Date(ms).toISOString().slice(0, 10);
}

/** Span bounds for the label. */
export interface WindowText {
  readonly from: string;
  readonly to: string;
}

/**
 * «26.12.2026 – 25.01.2027»: the window end is EXCLUSIVE, so a bound exactly at midnight is shown as the last day included.
 * A window not on day boundaries — with hours (the end as is, exclusive). Strings are `yyyy-MM-ddTHH:mm` in the project time zone from
 * the server; UTC arithmetic only as a calendar (no browser time zone).
 */
export function windowText(localFrom: string | null, localTo: string | null): WindowText | null {
  const from = parseLocal(localFrom);
  const to = parseLocal(localTo);
  if (from === null || to === null) return null;

  if (from.getUTCHours() === 0 && to.getUTCHours() === 0) {
    return { from: day(from), to: day(new Date(to.getTime() - 24 * 60 * 60 * 1000)) };
  }

  return { from: `${day(from)} ${time(from)}`, to: `${day(to)} ${time(to)}` };
}

function parseLocal(value: string | null): Date | null {
  const match = value === null ? null : /^(\d{4})-(\d{2})-(\d{2})T(\d{2}):(\d{2})/.exec(value);
  if (match === null) return null;
  const [, y, m, d, h, min] = match;

  return new Date(Date.UTC(Number(y), Number(m) - 1, Number(d), Number(h), Number(min)));
}

function pad(value: number): string {
  return String(value).padStart(2, '0');
}

function day(value: Date): string {
  return `${pad(value.getUTCDate())}.${pad(value.getUTCMonth() + 1)}.${String(value.getUTCFullYear())}`;
}

function time(value: Date): string {
  return `${pad(value.getUTCHours())}:${pad(value.getUTCMinutes())}`;
}
