import { describe, expect, it } from 'vitest';
import { readSeedSql } from '@/test/seedSql';

/**
 * F70: what the person is told when a paste into a registry was matched against a part of the entries only. A paste is matched by the code
 * or by the full name (`resolveLookup`), so both ways are named; a name that was pasted in full already leaves only the code.
 */
function textOf(key: string, lang: string): string {
  const row = new RegExp(`\\(N'${key.replace(/\./gu, '\\.')}',\\s*N'${lang}',\\s*N'((?:[^']|'')*)'(?:,\\s*\\d+)?\\)`, 'u').exec(readSeedSql());
  expect(row, `${key} (${lang}) is not in the seed`).not.toBeNull();

  return row?.[1] ?? '';
}

describe('F70: a paste that was matched against a part of the entries', () => {
  it.each([
    { lang: 'en', code: 'full code', name: 'full name' },
    { lang: 'ru', code: 'полный код', name: 'полное название' },
    { lang: 'kz', code: 'толық кодын', name: 'толық атауын' },
  ])('$lang: names the way by the code and the way by the name', ({ lang, code, name }) => {
    const text = textOf('registries.data.cutPaste', lang);

    expect(text).toContain(code);
    expect(text).toContain(name);
  });
});
