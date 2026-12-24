import { readdirSync, readFileSync } from 'node:fs';
import path from 'node:path';
import { describe, expect, it } from 'vitest';
import { seedDir } from '@/test/seedSql';

/**
 * The texts of the header screen live in one seed file: every key used by the screen exists in en, ru and kz,
 * with the same `{placeholders}`, and no key of the file is unused.
 */
const dir = path.resolve(__dirname, '..');
const seed = readFileSync(path.join(seedDir, 'features', 'PERMITS-header-editor.sql'), 'utf8');
const rows = [...seed.matchAll(/\(N'(permits\.editor\.header\.[\w.]+)', N'(en|ru|kz)', N'((?:[^']|'')*)'/g)].map((m) => ({ key: m[1]!, lang: m[2]!, text: m[3]! }));
const usedKeys = new Set(
  readdirSync(dir)
    .filter((f) => f.endsWith('.tsx') || f.endsWith('.ts'))
    .flatMap((f) => [...readFileSync(path.join(dir, f), 'utf8').matchAll(/'(permits\.editor\.header\.[\w.]+)'/g)].map((m) => m[1]!)),
);

describe('PERMITS-header-editor.sql', () => {
  it('every key used by the screen has en, ru and kz', () => {
    expect(usedKeys.size).toBeGreaterThan(40);
    for (const key of usedKeys)
      for (const lang of ['en', 'ru', 'kz']) expect(rows.some((r) => r.key === key && r.lang === lang), `${key} ${lang}`).toBe(true);
  });

  it('no key of the file is unused, none is twice, and the placeholders are the same in the three languages', () => {
    const keys = new Set(rows.map((r) => r.key));
    for (const key of keys) {
      expect(usedKeys.has(key), `unused ${key}`).toBe(true);
      const mine = rows.filter((r) => r.key === key);
      expect(mine, key).toHaveLength(3);
      const holders = mine.map((r) => [...r.text.matchAll(/\{(\w+)\}/g)].map((m) => m[1]!).sort().join(','));
      expect(new Set(holders).size, `placeholders of ${key}: ${holders.join(' | ')}`).toBe(1);
    }
  });

  it('is in the order the seed runs: ru/kz portion into #I18N, en portion into #UiEn', () => {
    expect(seed).toMatch(/INSERT INTO #I18N \(\[Key\], Lang, Val\)/);
    expect(seed).toMatch(/INSERT INTO #UiEn \(\[Key\], Lang, Val, Scope\)/);
    expect(seed.match(/OPTION \(RECOMPILE\);\s*GO/g)).toHaveLength(2);
  });
});
