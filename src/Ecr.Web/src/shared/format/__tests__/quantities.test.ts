import { afterEach, describe, expect, it, vi } from 'vitest';
import { loadCatalog, setLanguage, t } from '@/shared/i18n';

/** One number format per language: a tester saw «26,845» beside «22725» on one Kazakh screen. */
const strings = { count: '{count} entries', rows: 'Rows: {rows}', year: 'Year {year}', id: 'Entry {id}' };

async function load(lang: string): Promise<void> {
  vi.stubGlobal('fetch', vi.fn(async () => new Response(JSON.stringify({ language: lang, revision: 1, strings }), { status: 200, headers: { 'Content-Type': 'application/json' } })));
  await loadCatalog(lang, 'public');
  setLanguage(lang);
}

afterEach(() => {
  vi.unstubAllGlobals();
  vi.restoreAllMocks();
  vi.resetModules();
  setLanguage('en');
});

const plain = (text: string): string => text.replace(/[\u00a0\u202f]/g, ' ');

describe('quantities in the texts', () => {
  it.each([['en', '26,845'], ['ru', '26 845'], ['kz', '26 845']])('%s: a quantity is a number of the language, a year and an id are not', async (lang, expected) => {
    await import('@/shared/format');
    await load(lang);

    expect(plain(t('count', { count: 26845 }))).toBe(`${expected} entries`);
    expect(plain(t('rows', { rows: '26845' }))).toBe(`Rows: ${expected}`);
    expect(t('year', { year: 2026 })).toBe('Year 2026');
    expect(t('id', { id: 26845 })).toBe('Entry 26845');
  });

  it('kz in a browser that says it knows Kazakh and writes English numbers: as in Russian, read back the same', async () => {
    const real = Intl.NumberFormat;
    vi.spyOn(Intl, 'NumberFormat').mockImplementation(function (this: unknown, locales?: Intl.LocalesArgument, options?: Intl.NumberFormatOptions) {
      return new real(locales === 'kk' ? 'en' : locales, options);
    } as unknown as typeof Intl.NumberFormat);
    Object.assign(Intl.NumberFormat, { supportedLocalesOf: real.supportedLocalesOf.bind(real) });
    vi.resetModules();
    const { formatDecimal, formatNumber } = await import('@/shared/format');
    const { readNumber } = await import('@/features/grid/numberReading');

    expect(plain(formatNumber(26845.5, undefined, 'kz'))).toBe('26 845,5');
    expect(formatNumber(26845.5, undefined, 'en')).toBe('26,845.5');
    const { setLanguage: set } = await import('@/shared/i18n');
    set('kz');
    expect(plain(formatDecimal('26845.5') ?? '')).toBe('26 845,5');
    expect(readNumber('26 845,5')).toEqual(readNumber('26845.5'));
  });
});
