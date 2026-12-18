import type { CellSourceItem, RawWindow } from './api';

/*
 * ✎ D-603 крок 9: чисті функції «Звідки це значення» — підпис проміжку прив'язки, межі довільного діапазону й посилання
 * на «Дані з PI». Окремо від компонентів (fast refresh) і без залежностей — у тому самому лінивому чанку `piData`.
 */

/** Найдовший довільний діапазон, діб — стеля сервера (`CellSourceHandler.MaxRangeDays`). */
export const MaxRangeDays = 366;

const Day = 24 * 60 * 60 * 1000;

/**
 * «Дані з PI» для тега джерела. Лише параметри, які сторінка читає з адреси: `entity`, `tag` і, якщо передано
 * `range`, — `from`/`to` (дати UTC `yyyy-MM-dd`, `to` ВКЛЮЧНО, як у полях діапазону; ✎ D-603 хвіст B), щоб сторінка
 * відкрилася на тому самому проміжку. ⛔ Шлях літеральний: фіча не імпортує `app/routes`.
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
 * Діапазон з адреси «Даних з PI» (`from`/`to` — дати `yyyy-MM-dd`, `to` включно); `null` — параметра немає, дата не
 * ISO, порядок обернений або довше за {@link MaxRangeDays} (тоді сторінка лишається на пресеті).
 */
export function rangeOfUrl(from: string | null, to: string | null): RawWindow | null {
  if (from === null || to === null || !IsoDate.test(from) || !IsoDate.test(to)) return null;

  return rangeOfDates(from, to);
}

/**
 * Межі діапазону з дат (UTC): `to` — останній день ВКЛЮЧНО, тож кінець — наступна північ. `null` — дати немає,
 * порядок обернений або довше за {@link MaxRangeDays}.
 */
export function rangeOfDates(from: string, to: string): RawWindow | null {
  const start = Date.parse(`${from}T00:00:00Z`);
  const end = Date.parse(`${to}T00:00:00Z`) + Day;
  if (Number.isNaN(start) || Number.isNaN(end) || end <= start || end - start > MaxRangeDays * Day) return null;

  return { fromUtc: new Date(start).toISOString(), toUtc: new Date(end).toISOString() };
}

/** Дата (UTC) моменту для поля дати; для виключного кінця — день перед ним. */
export function dateOf(iso: string, exclusiveEnd: boolean): string {
  const ms = Date.parse(iso) - (exclusiveEnd ? 1 : 0);

  return Number.isNaN(ms) ? '' : new Date(ms).toISOString().slice(0, 10);
}

/** Межі проміжку для підпису. */
export interface WindowText {
  readonly from: string;
  readonly to: string;
}

/**
 * «26.12.2026 – 25.01.2027»: кінець вікна ВИКЛЮЧНИЙ, тож межа рівно опівночі показується останнім днем, що входить.
 * Вікно не по межах доби — з годинами (кінець як є, виключно). Рядки — `yyyy-MM-ddTHH:mm` у поясі проєкту від
 * сервера; арифметика в UTC лише як календар (без поясу браузера).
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
