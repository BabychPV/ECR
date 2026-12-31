import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';

type I18n = typeof import('@/shared/i18n');

const En = {
  ends: 'Ends in {days} {days|day|days} ({date})',
  kept: 'Only {count} of {total} {total|change|changes} {count|was|were} kept.',
  onlyEnglish: '{count} {count|row|rows}',
};
const Ru = {
  ends: 'Ещё {days} {days|день|дня|дней}',
  kept: 'Сохранено {count} из {total} {total|изменения|изменений}.',
};
const Kz = { ends: '{days} {days|күн|күн} қалды' };

let i18n: I18n;

/** The catalogue is the state of the module: every test takes a fresh one. */
beforeEach(async () => {
  vi.resetModules();
  i18n = await import('@/shared/i18n');
  vi.stubGlobal(
    'fetch',
    vi.fn((input: RequestInfo | URL) => {
      const code = /ui-strings\/(\w+)/.exec(String(input))?.[1] ?? 'en';
      const strings = code === 'ru' ? Ru : code === 'kz' ? Kz : En;
      return Promise.resolve(
        new Response(JSON.stringify({ languageCode: code, revision: 1, strings }), { status: 200, headers: { 'Content-Type': 'application/json' } }),
      );
    }),
  );
});

afterEach(() => {
  vi.unstubAllGlobals();
});

async function use(lang: 'en' | 'ru' | 'kz'): Promise<void> {
  await i18n.loadCatalog('en', 'public');
  await i18n.loadCatalog(lang, 'public');
  i18n.setLanguage(lang);
}

describe('the word beside a number (F412)', () => {
  it.each([[1, 'Ends in 1 day (x)'], [2, 'Ends in 2 days (x)'], [0, 'Ends in 0 days (x)'], [21, 'Ends in 21 days (x)']])('en: %s', async (days, text) => {
    await use('en');
    expect(i18n.t('ends', { days, date: 'x' })).toBe(text);
  });

  it.each([[1, 'Ещё 1 день'], [3, 'Ещё 3 дня'], [5, 'Ещё 5 дней'], [11, 'Ещё 11 дней'], [21, 'Ещё 21 день'], [22, 'Ещё 22 дня']])('ru: %s', async (days, text) => {
    await use('ru');
    expect(i18n.t('ends', { days })).toBe(text);
  });

  it('each word goes with its own number; two forms in ru are "one" and the rest', async () => {
    await use('en');
    expect(i18n.t('kept', { count: 1, total: 3 })).toBe('Only 1 of 3 changes was kept.');
    expect(i18n.t('kept', { count: 0, total: 1 })).toBe('Only 0 of 1 change were kept.');
    await use('ru');
    expect(i18n.t('kept', { count: 1, total: 21 })).toBe('Сохранено 1 из 21 изменения.');
    expect(i18n.t('kept', { count: 1, total: 3 })).toBe('Сохранено 1 из 3 изменений.');
  });

  it('a number already written for the reader counts too; a text that is no number takes the last form', async () => {
    await use('ru');
    expect(i18n.t('ends', { days: '1\u00a0231' })).toBe('Ещё 1\u00a0231 день');
    await use('en');
    expect(i18n.t('ends', { days: '1,231', date: 'x' })).toBe('Ends in 1,231 days (x)');
    expect(i18n.t('ends', { days: '—', date: 'x' })).toBe('Ends in — days (x)');
  });

  it('a text that a language lacks is shown in English, by the rule of English', async () => {
    await use('ru');
    expect(i18n.t('onlyEnglish', { count: 21 })).toBe('21 rows');
  });

  it('kz has a rule of its own, and the forms are never shown as they are written', async () => {
    await use('kz');
    expect(i18n.t('ends', { days: 1 })).toBe('1 күн қалды');
  });
});
