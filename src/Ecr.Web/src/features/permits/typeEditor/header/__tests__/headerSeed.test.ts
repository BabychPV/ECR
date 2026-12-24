import { readdirSync, readFileSync } from 'node:fs';
import path from 'node:path';
import { describe, expect, it } from 'vitest';
import { seedDir } from '@/test/seedSql';

/**
 * The texts of the header screen live in two seed files: every key used by the screen exists in en, ru and kz,
 * with the same `{placeholders}`, and no key of the files is unused.
 */
const dir = path.resolve(__dirname, '..');
const seeds = ['PERMITS-header-editor.sql', 'PERMITS-header-values.sql'].map((file) => ({ file, sql: readFileSync(path.join(seedDir, 'features', file), 'utf8') }));
const seed = seeds.map((one) => one.sql).join('\n');
const rows = [...seed.matchAll(/\(N'(permits\.editor\.header\.[\w.]+)', N'(en|ru|kz)', N'((?:[^']|'')*)'/g)].map((m) => ({ key: m[1]!, lang: m[2]!, text: m[3]! }));
const usedKeys = new Set(
  readdirSync(dir)
    .filter((f) => f.endsWith('.tsx') || f.endsWith('.ts'))
    .flatMap((f) => [...readFileSync(path.join(dir, f), 'utf8').matchAll(/'(permits\.editor\.header\.[\w.]+)'/g)].map((m) => m[1]!)),
);

describe('texts of the permit header screen', () => {
  it('every key used by the screen has en, ru and kz', () => {
    expect(usedKeys.size).toBeGreaterThan(40);
    for (const key of usedKeys)
      for (const lang of ['en', 'ru', 'kz']) expect(rows.some((r) => r.key === key && r.lang === lang), `${key} ${lang}`).toBe(true);
  });

  it('no key of the files is unused, none is twice, and the placeholders are the same in the three languages', () => {
    const keys = new Set(rows.map((r) => r.key));
    for (const key of keys) {
      expect(usedKeys.has(key), `unused ${key}`).toBe(true);
      const mine = rows.filter((r) => r.key === key);
      expect(mine, key).toHaveLength(3);
      const holders = mine.map((r) => [...r.text.matchAll(/\{(\w+)\}/g)].map((m) => m[1]!).sort().join(','));
      expect(new Set(holders).size, `placeholders of ${key}: ${holders.join(' | ')}`).toBe(1);
    }
  });

  it.each(seeds)('$file is in the order the seed runs: ru/kz portion into #I18N, en portion into #UiEn', ({ sql }) => {
    expect(sql).toMatch(/INSERT INTO #I18N \(\[Key\], Lang, Val\)/);
    expect(sql).toMatch(/INSERT INTO #UiEn \(\[Key\], Lang, Val, Scope\)/);
    expect(sql.match(/OPTION \(RECOMPILE\);\s*GO/g)).toHaveLength(2);
  });
});
