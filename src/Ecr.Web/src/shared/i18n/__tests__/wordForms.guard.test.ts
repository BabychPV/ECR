import { readdirSync, readFileSync, statSync } from 'node:fs';
import path from 'node:path';
import { describe, expect, it } from 'vitest';
import { withForms } from '@/shared/i18n';
import { readSeedSql } from '@/test/seedSql';

/**
 * F412: nobody sees the notation of the word forms, `{days|day|days}`. Three things together say so for every text of the seed:
 * the forms are readable, the text always goes through `t()`, and `t()` is always given the number.
 *
 * Mutation: read one of the texts without its number, or misspell a name in a text - red with the key.
 */
const Form = /\{(\w+)\|[^{}]*\}/g;

/** The current texts with forms: a changed text has two texts in its row and stands in the catalogue once more. */
const texts = [...readSeedSql().matchAll(/\(N'([\w.-]+)',\s*N'(en|ru|kz)',\s*N'((?:[^']|'')*)'(?:,\s*\d+)?\s*\)/g)]
  .map((row) => ({ key: row[1]!, lang: row[2]!, text: row[3]!.replaceAll("''", "'") }))
  .filter(({ text }) => text.includes('|') && new RegExp(Form.source).test(text));

function sources(dir: string): string[] {
  return readdirSync(dir).flatMap((name) => {
    const full = path.join(dir, name);
    if (statSync(full).isDirectory()) return name === '__tests__' || name === 'test' ? [] : sources(full);
    return /\.tsx?$/.test(name) ? [full] : [];
  });
}

describe('the notation of the word forms stays inside (F412)', () => {
  // Kazakh keeps one form of a noun after any number, so its texts have none.
  it('there are such texts in the languages that need them', () => {
    for (const lang of ['en', 'ru']) expect(texts.filter((text) => text.lang === lang).length, lang).toBeGreaterThan(0);
    expect(texts.length).toBeGreaterThan(150);
  });

  it('every text comes out without it, for one, a few and many', () => {
    const left = texts.flatMap(({ key, lang, text }) => {
      const names = [...text.matchAll(Form)].map((form) => form[1]!);
      return [1, 2, 5, 21].filter((count) => /[{][^}]*\||\|[^{]*\}/.test(withForms(text, Object.fromEntries(names.map((name) => [name, count])), lang)))
        .map((count) => `${lang} ${key} ${String(count)}`);
    });
    expect(left).toEqual([]);
  });

  it('the number of a form is a number the text shows', () => {
    expect(
      texts.flatMap(({ key, lang, text }) => [...text.matchAll(Form)].filter((form) => !text.includes(`{${form[1]!}}`)).map((form) => `${lang} ${key}: ${form[1]!}`)),
    ).toEqual([]);
  });

  it('the program reads such a text only through t() and with its numbers', () => {
    const forms = new Map<string, Set<string>>();
    for (const { key, text } of texts) {
      const names = forms.get(key) ?? new Set<string>();
      for (const form of text.matchAll(Form)) names.add(form[1]!);
      forms.set(key, names);
    }

    const wrong: string[] = [];
    const read = new Set<string>();
    for (const file of sources(path.resolve(process.cwd(), 'src'))) {
      const code = readFileSync(file, 'utf8');
      for (const name of code.matchAll(/(["'])([a-zA-Z][\w-]*(?:\.[\w-]+)+)\1/g)) {
        const names = forms.get(name[2]!);
        if (names === undefined) continue;
        read.add(name[2]!);
        const place = `${path.basename(file)}: ${name[2]!}`;
        const after = code.slice(name.index + name[0].length);
        if (!/\bt\(\s*$/.test(code.slice(0, name.index)) || !/^\s*,/.test(after)) {
          wrong.push(`${place} is not read with t(key, numbers)`);
          continue;
        }
        // Numbers written on the spot; what comes as a variable is not looked into.
        const given = /^\s*,\s*\{((?:[^{}]|\{[^{}]*\})*)\}/.exec(after)?.[1];
        if (given === undefined || given.includes('...')) continue;
        for (const number of names) if (!new RegExp(`\\b${number}\\b`).test(given)) wrong.push(`${place} is not given ${number}`);
      }
    }
    expect(wrong).toEqual([]);
    expect([...forms.keys()].filter((key) => !read.has(key))).toEqual([]);
  });
});
