import { afterEach, describe, expect, it, vi } from 'vitest';
import { readSeedSql } from '@/test/seedSql';

/**
 * F66: a browser that claims to know `kk` but has no names of the months writes root data: the deadline read "M05 16". A browser without
 * `kk` at all wrote the English "May 16". The names come from the catalogue (`periods.month.N`, the real seed), whatever the browser has.
 */
const Real = Intl.DateTimeFormat;
const At = new Date(Date.UTC(2026, 4, 16, 8, 5));
const Utc = { timeZone: 'UTC' } as const;

/** Names of the months from the real seed. */
function seedMonths(lang: string): Record<string, string> {
  const strings: Record<string, string> = {};
  for (const match of readSeedSql().matchAll(/\(N'(periods\.month[\w.]*)',\s*N'(\w+)',\s*N'([^']*)'/g)) {
    if (match[2] === lang) strings[match[1] ?? ''] = match[3] ?? '';
  }

  return strings;
}

type Browser = 'no names of months' | 'no kk';

async function load(browser: Browser, lang = 'kz', withCatalog = true) {
  vi.resetModules();
  if (browser === 'no kk') {
    const real = Intl.NumberFormat.supportedLocalesOf.bind(Intl.NumberFormat);
    vi.spyOn(Intl.NumberFormat, 'supportedLocalesOf').mockImplementation((tags, options) => real(tags, options).filter((tag) => !tag.startsWith('kk')));
  } else {
    // What the root data writes: months are "M05", days of the week are English.
    vi.spyOn(Intl, 'DateTimeFormat').mockImplementation(function (locales?: string | string[], options?: Intl.DateTimeFormatOptions) {
      if (locales !== 'kk') return new Real(locales, options);
      const root = new Real('en', { hourCycle: 'h23', ...options });

      return { format: (at: Date) => root.format(at).replace(/\bMay\b/, 'M05').replace(/\bOct(ober)?\b/, 'M10') } as unknown as Intl.DateTimeFormat;
    } as unknown as typeof Intl.DateTimeFormat);
  }

  const i18n = await import('@/shared/i18n');
  if (withCatalog) {
    const body = JSON.stringify({ languageCode: lang, revision: 1, strings: seedMonths(lang) });
    vi.stubGlobal('fetch', vi.fn(async () => new Response(body, { status: 200, headers: { 'Content-Type': 'application/json' } })));
    await i18n.loadCatalog(lang, 'public');
  }
  i18n.setLanguage(lang);

  return import('@/shared/format');
}

afterEach(() => {
  vi.unstubAllGlobals();
  vi.restoreAllMocks();
  localStorage.clear();
});

describe.each<Browser>(['no names of months', 'no kk'])('F66: kz dates in a browser with %s', (browser) => {
  it.each<[string, Intl.DateTimeFormatOptions, string]>([
    ['the deadline: day and short month', { day: 'numeric', month: 'short' }, '16 мам.'],
    ['a short month alone', { month: 'short' }, 'мам.'],
    ['a long month alone', { month: 'long' }, 'Мамыр'],
    ['a long month and the year', { month: 'long', year: 'numeric' }, 'Мамыр 2026'],
    ['a day and a long month', { day: 'numeric', month: 'long' }, '16 мамыр'],
    ['day, short month and two digits of the year', { day: '2-digit', month: 'short', year: '2-digit' }, '16.05.26'],
    ['a medium date in a given zone', { dateStyle: 'medium' }, '16.05.2026'],
    ['a medium date with seconds', { dateStyle: 'medium', timeStyle: 'medium' }, '16.05.2026, 08:05:00'],
    ['a medium date with minutes', { dateStyle: 'medium', timeStyle: 'short' }, '16.05.2026, 08:05'],
    ['a short month with the time', { day: 'numeric', month: 'short', hour: '2-digit', minute: '2-digit', hourCycle: 'h23' }, '16 мам., 08:05'],
  ])('%s', async (_name, options, expected) => {
    const { formatDate } = await load(browser);

    expect(formatDate(At, { ...options, ...Utc })).toBe(expected);
  });

  it('the day of the week does not bring the month of the browser back', async () => {
    const { formatDate } = await load(browser);

    for (const options of [{ dateStyle: 'full' }, { weekday: 'short', day: 'numeric', month: 'short' }] as const) {
      expect(formatDate(At, { ...options, ...Utc })).not.toMatch(/M05|May/);
    }
  });

  it('the month is the one of the asked zone, not of the reader', async () => {
    const { formatDate } = await load(browser);

    expect(formatDate(new Date('2026-04-30T20:00:00Z'), { day: 'numeric', month: 'short', timeZone: 'Asia/Atyrau' })).toBe('1 мам.');
  });

  it('no texts yet: numbers, never "M05"', async () => {
    const { formatDate } = await load(browser, 'kz', false);

    expect(formatDate(At, { day: 'numeric', month: 'short', ...Utc })).toBe('16.05');
  });
});

describe('F66: en and ru stay as the browser writes them', () => {
  it.each(['en', 'ru'])('%s', async (lang) => {
    const { formatDate } = await load('no names of months', lang);

    for (const options of [{ day: 'numeric', month: 'short' }, { month: 'long', year: 'numeric' }, { dateStyle: 'medium' }, { dateStyle: 'full' }] as const) {
      expect(formatDate(At, { ...options, ...Utc })).toBe(new Real(lang, { ...options, ...Utc }).format(At));
    }
  });
});
