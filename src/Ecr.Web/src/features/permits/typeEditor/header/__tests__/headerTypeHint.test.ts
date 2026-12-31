import { readFileSync } from 'node:fs';
import path from 'node:path';
import { afterAll, beforeAll, describe, expect, it, vi } from 'vitest';
import { loadCatalog, setLanguage } from '@/shared/i18n';
import { seedDir } from '@/test/seedSql';
import { headerTypeHint } from '../headerTypeHint';

/**
 * The line under "Type" with the real texts of the three languages, for each count at which a sentence changes.
 *
 * Mutations: `use.permits >= permitCount` gone - "all" is red; the `null` line gone - "says nothing" is red.
 */
const sql = readFileSync(path.join(seedDir, 'features', 'PERMITS-header-values.sql'), 'utf8');
const texts = new Map([...sql.matchAll(/\(N'([\w.]+)', N'(en|ru|kz)', N'([^']*)'/g)].map((m) => [`${m[2]!}:${m[1]!}`, m[3]!]));

/** The real `t()` puts the sentence together: the word beside a number has its forms in the text. */
beforeAll(async () => {
  vi.stubGlobal('fetch', vi.fn((input: RequestInfo | URL) => {
    const code = /ui-strings\/(\w+)/.exec(String(input))?.[1] ?? 'en';
    const strings = Object.fromEntries([...texts].filter(([key]) => key.startsWith(`${code}:`)).map(([key, text]) => [key.slice(3), text]));
    return Promise.resolve(new Response(JSON.stringify({ languageCode: code, revision: 1, strings }), { status: 200, headers: { 'Content-Type': 'application/json' } }));
  }));
  for (const code of ['en', 'ru', 'kz']) await loadCatalog(code, 'private');
});

afterAll(() => {
  setLanguage('en');
  vi.unstubAllGlobals();
});

const hint = (language: string, permits: number | null, total: number): string | null => {
  setLanguage(language);
  return headerTypeHint('Date', { permits }, total);
};

describe('headerTypeHint', () => {
  it.each([
    ['en', 0, 42, '0 of 42 permits have a value.'],
    ['en', 1, 42, '1 of 42 permits has a value.'],
    ['en', 2, 42, '2 of 42 permits have a value.'],
    ['en', 5, 42, '5 of 42 permits have a value.'],
    ['en', 42, 42, 'All 42 permits have a value.'],
    ['en', 2, 2, 'All 2 permits have a value.'],
    ['en', 1, 1, 'The only permit has a value.'],
    ['en', 0, 1, 'No values yet.'],
    ['en', 0, 0, 'No values yet.'],
    ['ru', 0, 42, 'Значение есть у разрешений: 0 из 42.'],
    ['ru', 1, 42, 'Значение есть у одного разрешения (1 из 42).'],
    ['ru', 2, 42, 'Значение есть у разрешений: 2 из 42.'],
    ['ru', 5, 21, 'Значение есть у разрешений: 5 из 21.'],
    ['ru', 42, 42, 'Значение есть у всех разрешений (42).'],
    ['ru', 1, 1, 'Значение есть у единственного разрешения.'],
    ['ru', 0, 0, 'Значений пока нет.'],
    ['kz', 0, 42, '42 рұқсаттың 0 рұқсатында мән бар.'],
    ['kz', 1, 42, '42 рұқсаттың 1 рұқсатында мән бар.'],
    ['kz', 5, 42, '42 рұқсаттың 5 рұқсатында мән бар.'],
    ['kz', 42, 42, 'Барлық 42 рұқсатта мән бар.'],
    ['kz', 1, 1, 'Жалғыз рұқсатта мән бар.'],
    ['kz', 0, 0, 'Әзірге мәндер жоқ.'],
  ])('%s: %i of %i', (language, permits, total, sentence) => {
    expect(hint(language, permits, total)).toBe(sentence);
  });

  it('says nothing while the number is not known', () => {
    for (const language of ['en', 'ru', 'kz']) expect(hint(language, null, 0)).toBeNull();
  });

  it('a field that is only in the draft has no values, and a flag says what it is for', () => {
    setLanguage('en');
    expect(headerTypeHint('Date', undefined, 42)).toBe('No values yet.');
    expect(headerTypeHint('Bool', { permits: 9 }, 42)).toBe('A Yes / No field is a flag: rules can use it by its code.');
    expect(headerTypeHint('Bool', { permits: null }, 0)).toBe('A Yes / No field is a flag: rules can use it by its code.');
  });
});
