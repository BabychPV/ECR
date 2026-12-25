import { hasText, language, t, type Language } from '@/shared/i18n';
import { formatLocale } from './locale';
import { catalogMonthName } from './monthName';

/**
 * Дати й час — локаллю продукту (`D15-09`).
 *
 * ⛔ Порядок складників дати НЕ косметичний: `03.09.2026` і `9/3/2026` — це
 * третє вересня і дев'яте березня. У звітності про викиди різниця між ними
 * вартує стільки ж, скільки помилка в цифрі.
 */

/**
 * Що приймається на вхід.
 *
 * ⚠ `string` тут не для зручності: сервер віддає моменти рядком ISO-8601, і
 * вимога робити `new Date(...)` на кожному місці виклику означала б, що
 * перевірка на «дата не розібралася» теж живе на кожному місці виклику — тобто
 * подекуди її не буде.
 */
export type DateLike = Date | string | number | null | undefined;

/**
 * Пам'ять форматувальників.
 *
 * ⛔ `new Intl.DateTimeFormat(...)` — найдорожчий виклик у цьому модулі
 * (розбір тега, підняття даних ICU). Сітка документа малює тисячі комірок, і
 * без кешу кожен рендер створював би тисячі однакових об'єктів.
 */
const formatters = new Map<string, Intl.DateTimeFormat>();

function formatter(locale: string, options: Intl.DateTimeFormatOptions): Intl.DateTimeFormat {
  const key = `${locale}|${JSON.stringify(options)}`;

  const hit = formatters.get(key);
  if (hit !== undefined) return hit;

  /*
   * ⚠ Тут навмисно НЕМАЄ `try`. Локаль уже перевірена в `formatLocale()` —
   * вона приходить ззовні (рядок із реєстру мов) і кинути не може. А `options`
   * приходять із НАШОГО ж коду, літералом на місці виклику: проковтнути
   * помилку в них означало б мовчки показати не те, що написано в коді.
   * Заборона з умови стосується саме зовнішнього рядка конфігурації, а не
   * власних помилок програмування.
   */
  const made = new Intl.DateTimeFormat(locale, options);
  formatters.set(key, made);

  return made;
}

/**
 * Дата БЕЗ часу: рівно `2026-01-01`, без `T`, без зони.
 *
 * ⚠ Саме ця форма, а не «рядок, схожий на дату»: специфікація ECMAScript
 * велить читати як UTC саме її, і саме з неї береться зсув на добу нижче.
 */
const DateOnly = /^(\d{4})-(\d{2})-(\d{2})$/;

/**
 * Момент або `null`, якщо його встановити не вдалося.
 *
 * ⚠ `Number.isNaN(getTime())` — єдина працююча перевірка: `new Date('дурниця')`
 * повертає ОБ'ЄКТ `Date`, а не `null` і не виняток.
 *
 * ⛔ Дата без часу читається як МІСЦЕВА північ, а не як UTC. Це не педантизм —
 * наслідок зміряний:
 *
 *   new Date('2026-01-01')                        → 2026-01-01T00:00:00.000Z
 *   Intl(en, timeZone: 'America/New_York').format → «Dec 31, 2025»
 *
 * Тобто дата набуття чинності методології чи межа дії запису довідника
 * З'ЇЖДЖАЄ НА ДОБУ для кожного користувача в мінусовому зсуві. Сервер у таких
 * полях віддає саме КАЛЕНДАРНУ дату (`validFrom`, `effectiveFrom`,
 * `startsAt`), а календарна дата не має години взагалі — перетворювати її
 * через UTC означає приписати їй годину, якої в ній немає.
 *
 * ⚠ Чесно про межу: у поточного замовника зсув ДОДАТНИЙ (UTC+5), як і в
 * Києві, тож на їхніх екранах цей зсув не проявляється. Виправлено тому, що
 * ціна нульова, а відмова тиха: вона не падає, не логується й помітна лише
 * тому, хто знає правильну дату.
 */
function moment(value: DateLike): Date | null {
  if (value === null || value === undefined) return null;

  if (typeof value === 'string') {
    const parts = DateOnly.exec(value);

    if (parts !== null) {
      const at = new Date(Number(parts[1]), Number(parts[2]) - 1, Number(parts[3]));

      return Number.isNaN(at.getTime()) ? null : at;
    }
  }

  const at = value instanceof Date ? value : new Date(value);

  return Number.isNaN(at.getTime()) ? null : at;
}

/**
 * Порожньо на вході — порожньо на виході.
 *
 * ⚠ НЕ «сьогодні» і не прочерк. Підставити поточний час замість відсутнього
 * означало б збрехати про дані (той самий клас, що `BE-06`), а вибір видимої
 * позначки («—», «немає даних») належить екрану: він знає, чи це порожня
 * комірка таблиці, чи пропущене поле картки. Модуль форматування каталогу
 * рядків не бачить і вигадувати напис не має права.
 */
const Nothing = '';

const DateOptions: Intl.DateTimeFormatOptions = { dateStyle: 'medium' };
const DateTimeOptions: Intl.DateTimeFormatOptions = { dateStyle: 'medium', timeStyle: 'short' };
const TimeOptions: Intl.DateTimeFormatOptions = { timeStyle: 'short' };

/** Дата без часу, мовою інтерфейсу. */
export function formatDate(value: DateLike, options?: Intl.DateTimeFormatOptions, lang?: Language): string {
  return format(value, options ?? DateOptions, lang);
}

/** Дата з годиною й хвилиною, мовою інтерфейсу. */
export function formatDateTime(value: DateLike, options?: Intl.DateTimeFormatOptions, lang?: Language): string {
  return format(value, options ?? DateTimeOptions, lang);
}

/**
 * ✎ P-1124-4: дата з годиною в 24-годинному записі для ВСІХ мов — стовпець часу журналів аудиту. «9:12 PM» поруч
 * зі «21:12» майданчика читалося як дві різні події; людина просила один рядок і місцевий час.
 * ⚠ Пояс — читача (без `timeZone`), якщо місце виклику не задало інший.
 */
export const DateTime24Options: Intl.DateTimeFormatOptions = { dateStyle: 'medium', timeStyle: 'short', hourCycle: 'h23' };

/** Дата з годиною в 24-годинному записі (`DateTime24Options`), мовою інтерфейсу; `timeZone` — необов'язковий пояс. */
export function formatDateTime24(value: DateLike, timeZone?: string, lang?: Language): string {
  return format(value, timeZone === undefined ? DateTime24Options : { ...DateTime24Options, timeZone }, lang);
}

/**
 * Лише час.
 *
 * ⚠ 12- чи 24-годинний запис визначає ЛОКАЛЬ, а не наш вибір: `en` дає
 * `2:05 PM`, `ru` і `kk` — `14:05`. Саме тому тут `timeStyle`, а не
 * `hour`/`minute` з `hour12`: другий варіант нав'язав би одній з мов чужий
 * для неї запис.
 */
export function formatTime(value: DateLike, options?: Intl.DateTimeFormatOptions, lang?: Language): string {
  return format(value, options ?? TimeOptions, lang);
}

function format(value: DateLike, options: Intl.DateTimeFormatOptions, lang?: Language): string {
  const at = moment(value);
  if (at === null) return Nothing;

  const locale = formatLocale(lang);

  if ((locale !== 'kk' || !kkMonthsUsable()) && (lang ?? language()) === 'kz') {
    const manual = kzDate(at, options, locale);
    if (manual !== null) return manual;
  }

  return formatter(locale, options).format(at);
}

let kkMonths: boolean | undefined;

/**
 * P3-N9: у частини браузерів `supportedLocalesOf('kk')` каже «так», а даних про місяці немає - `dateStyle: 'medium'`
 * дає «2026 M10 2» (діалог «Activate permit» у kz). Зондуємо раз: довгий місяць `kk` має бути словом із літер,
 * а не «M10» і не англійським «October». Не пройшов - запис `kzDate`, як і без ICU.
 */
function kkMonthsUsable(): boolean {
  if (kkMonths === undefined) {
    const name = new Intl.DateTimeFormat('kk', { month: 'long', timeZone: 'UTC' }).format(new Date(Date.UTC(2026, 9, 1)));
    kkMonths = /^\p{L}{3,}$/u.test(name) && !/^October$/i.test(name);
  }

  return kkMonths;
}

/** A month asked for by its name ("May"), not by its number. */
const isNamed = (month: Intl.DateTimeFormatOptions['month']): boolean => month === 'long' || month === 'short' || month === 'narrow';

/** The time of the day the options ask for; `null` - none. Kazakh writes 24 hours. */
function timeOf(options: Intl.DateTimeFormatOptions): Intl.DateTimeFormatOptions | null {
  const { timeStyle, hour, minute, second } = options;
  if (timeStyle !== undefined) return { hour: '2-digit', minute: '2-digit', ...(timeStyle === 'short' ? {} : { second: '2-digit' }), hourCycle: 'h23' };
  if (hour === undefined && minute === undefined && second === undefined) return null;

  return {
    ...(hour === undefined ? {} : { hour }),
    ...(minute === undefined ? {} : { minute }),
    ...(second === undefined ? {} : { second }),
    hourCycle: 'h23',
  };
}

/**
 * CL-20 (B-6), P3-N9, F66: a Kazakh date in a browser that has no Kazakh names of the months (Chrome and Edge: no `kk` at all, or root
 * data that write "2026 M05 16"). A whole date is written in numbers (`16.05.2026`); a day and a month, or a month alone, take the name
 * from the texts of the product, in the way a browser with full data writes it: `16 мам.`, `Мамыр`.
 *
 * The parts are written by `ru` (every browser has it): `dd.MM.yyyy` and `HH:mm` are the same in `kk-KZ`. Not known here: names of the
 * days of the week, the texts have none, so the day of the week stays as the browser writes it. `null` - nothing here needs the name of
 * a month, the browser writes it itself.
 */
function kzDate(at: Date, options: Intl.DateTimeFormatOptions, locale: string): string | null {
  const { dateStyle, month, day, year, timeZone } = options;
  if (dateStyle === undefined && options.timeStyle === undefined && !isNamed(month)) return null;

  const zone: Intl.DateTimeFormatOptions = timeZone === undefined ? {} : { timeZone };
  const write = (part: Intl.DateTimeFormatOptions): string => formatter('ru', { ...part, ...zone }).format(at);
  const parts: string[] = [];

  if (dateStyle !== undefined || (day !== undefined && year !== undefined)) {
    parts.push(write({ day: '2-digit', month: '2-digit', year: year ?? 'numeric' }));
  } else if (isNamed(month)) {
    const text = kzMonth(write, options);
    if (text === null) return null;
    parts.push(text);
  }

  const weekday = dateStyle === 'full' ? 'long' : options.weekday;
  if (weekday !== undefined) parts.push(formatter(locale, { weekday, ...zone }).format(at));
  const time = timeOf(options);
  if (time !== null) parts.push(write(time));

  return parts.join(', ');
}

/** A named month with a day, with a year or alone; without the texts - numbers, and `null` for a month alone. */
function kzMonth(write: (part: Intl.DateTimeFormatOptions) => string, { month, day, year }: Intl.DateTimeFormatOptions): string | null {
  // The texts are those of the language of the interface; `lang` of the caller may be another one.
  const name = language() === 'kz' ? catalogMonthName(Number(write({ month: 'numeric' }))) : null;

  if (year !== undefined) {
    return name !== null && hasText('periods.monthOf')
      ? t('periods.monthOf', { month: name, year: write({ year }) })
      : write({ month: '2-digit', year: 'numeric' });
  }
  if (name === null) return day === undefined ? null : write({ day: '2-digit', month: '2-digit' });
  if (month === 'long') return day === undefined ? name : `${write({ day })} ${name.toLowerCase()}`;
  // The short name of a month is its first three letters in all twelve (`қаң.` … `жел.`).
  const short = `${name.slice(0, 3).toLowerCase()}.`;

  return day === undefined ? short : `${write({ day })} ${short}`;
}
