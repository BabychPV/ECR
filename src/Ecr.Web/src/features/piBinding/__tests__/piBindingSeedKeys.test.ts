import { readFileSync, readdirSync } from 'node:fs';
import path from 'node:path';
import { describe, expect, it } from 'vitest';
import { readSeedSql } from '@/test/seedSql';

/**
 * ✎ integ-pi-binding-next: every `piBinding.*` key requested by the "PI" tab and binding dialog files is in the seed
 * in three languages with the same placeholders; the English one has no Cyrillic.
 *
 * ⚠ Mutation: remove the `piBinding.group.removeAll` line (any language) from `PIB-binding-next.sql` — the test turns red.
 */
const dir = path.resolve(process.cwd(), 'src', 'features', 'piBinding');
const files = readdirSync(dir)
  .filter((f) => /\.tsx?$/.test(f))
  .map((f) => path.join(dir, f));

const used = new Set<string>();
for (const file of files) {
  for (const match of readFileSync(file, 'utf8').matchAll(/'(piBinding(?:\.[A-Za-z0-9]+)+)'/g)) {
    used.add(match[1] as string);
  }
}

const seed = readSeedSql();

function valueOf(key: string, lang: 'en' | 'ru' | 'kz'): string | undefined {
  const escaped = key.replace(/\./g, '\\.');
  const pattern = new RegExp(`\\(N'${escaped}',\\s*N'${lang}',\\s*N'((?:[^']|'')*)'`, 'g');
  let last: string | undefined;
  for (const match of seed.matchAll(pattern)) last = (match[1] as string).replace(/''/g, "'");

  return last;
}

const placeholders = (text: string): string =>
  [...text.matchAll(/\{(\w+)\}/g)]
    .map((m) => m[1])
    .sort()
    .join(',');

describe('piBinding: string catalog keys in the seed', () => {
  it('the code really requests the new integ-pi-binding-next keys', () => {
    for (const key of ['piBinding.routedTable', 'piBinding.group.removeAll', 'piBinding.window.daysBeforeEndRange']) {
      expect(used.has(key), key).toBe(true);
    }
  });

  it.each([...used].sort())('%s — en/ru/kz with the same placeholders', (key) => {
    const en = valueOf(key, 'en');
    const ru = valueOf(key, 'ru');
    const kz = valueOf(key, 'kz');
    expect(en, `${key} en`).toBeDefined();
    expect(ru, `${key} ru`).toBeDefined();
    expect(kz, `${key} kz`).toBeDefined();
    expect(/[А-Яа-яІіЇїЄєҚқҒғҮүҰұӨөҺһӘә]/.test(en!), `${key}: en has no Cyrillic`).toBe(false);
    expect(placeholders(ru!), `${key} ru`).toBe(placeholders(en!));
    expect(placeholders(kz!), `${key} kz`).toBe(placeholders(en!));
  });
});
