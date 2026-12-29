import { readFileSync } from 'node:fs';
import path from 'node:path';
import { describe, expect, it } from 'vitest';
import { readSeedSql } from '@/test/seedSql';
import { operatorsFor } from '../tableQuery';

/** integ-table-filter-sort: усі ключі `grid.query.*` з коду є в сіді трьома мовами з тими самими підстановками; en без кирилиці. */
const seed = readSeedSql();
const dir = path.resolve(process.cwd(), 'src', 'features', 'grid');
const sources = ['TableQueryBar.tsx', 'FilterEditor.tsx', 'GridStatusBar.tsx', 'DocumentGrid.tsx', 'paging/useServerQuery.ts'].map((f) => readFileSync(path.join(dir, f), 'utf8')).join('\n');

const literal = [...sources.matchAll(/t\(\s*'(grid\.query\.[A-Za-z.]+)'/g), ...sources.matchAll(/'(grid\.query\.[A-Za-z]+)'/g)].map((m) => m[1]!);
const ops = (['number', 'text', 'date', 'set', 'bool'] as const).flatMap((k) => operatorsFor(k)).map((op) => `grid.query.op.${op}`);
const keys = [...new Set([...literal, ...ops])];

function value(key: string, lang: 'en' | 'ru' | 'kz'): string | undefined {
  const k = key.replace(/\./g, '\\.');
  const re = new RegExp(lang === 'en' ? `\\(N'${k}', N'en', N'((?:[^']|'')*)', [01]\\)` : `\\(N'${k}', N'${lang}', N'((?:[^']|'')*)'\\)`, 'g');
  let v: string | undefined;
  for (const m of seed.matchAll(re)) v = m[1]!.replace(/''/g, "'");
  return v;
}

describe('grid.query.* у сіді', () => {
  it('ключів знайдено багато (сторож не порожній)', () => expect(keys.length).toBeGreaterThan(30));
  it.each(keys)('%s', (key) => {
    const params = (value(key, 'en') ?? '').match(/\{\w+\}/g) ?? [];
    for (const lang of ['en', 'ru', 'kz'] as const) {
      const v = value(key, lang);
      expect(v, `${key} ${lang}`).toBeDefined();
      for (const p of params) expect(v).toContain(p);
    }
    expect(value(key, 'en')).not.toMatch(/[А-Яа-яЁёӘәҒғҚқҢңӨөҰұҮүҺһІі]/);
  });
});
