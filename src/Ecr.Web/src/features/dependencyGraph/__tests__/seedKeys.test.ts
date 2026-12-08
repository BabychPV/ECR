import { readFileSync } from 'node:fs';
import path from 'node:path';
import { describe, expect, it } from 'vitest';
import { readSeedSql } from '@/test/seedSql';

/**
 * P-1208-DEPGRAPH-A: кожен ключ `dependencyGraph.*`, який просить екран «Граф залежностей» (сторінка, схема), є в сіді
 * трьома мовами з однаковими підстановками; англійський текст — без кирилиці.
 *
 * ⚠ Мутація: прибрати рядок `dependencyGraph.onlyLinked` (будь-якої мови) з `UI-dependency-graph-a.sql` — тест червоний.
 */
const webRoot = process.cwd();
const files = [
  path.resolve(webRoot, 'src', 'pages', 'admin', 'DependencyGraphPage.tsx'),
  path.resolve(webRoot, 'src', 'features', 'dependencyGraph', 'DependencyDiagram.tsx'),
];

const used = new Set<string>();
for (const file of files) {
  for (const match of readFileSync(file, 'utf8').matchAll(/'(dependencyGraph(?:\.[A-Za-z0-9]+)+)'/g)) {
    used.add(match[1] as string);
  }
}

const seed = readSeedSql();

/** Останнє значення ключа мовою (сід виконується по порядку; пізніший рядок — чинний для перевірки підстановок). */
function valueOf(key: string, lang: 'en' | 'ru' | 'kz'): string | undefined {
  const escaped = key.replace(/\./g, '\\.');
  const pattern = new RegExp(`\\(N'${escaped}', N'${lang}', N'((?:[^']|'')*)'`, 'g');
  let last: string | undefined;
  for (const match of seed.matchAll(pattern)) last = (match[1] as string).replace(/''/g, "'");

  return last;
}

const placeholders = (text: string): string => [...text.matchAll(/\{(\w+)\}/g)].map((m) => m[1]).sort().join(',');

describe('Граф залежностей: ключі каталогу в сіді (P-1208-DEPGRAPH-A)', () => {
  it('код справді просить ключі (регулярка не порожня)', () => {
    expect(used.size).toBeGreaterThan(40);
    expect(used.has('dependencyGraph.onlyLinked')).toBe(true);
  });

  it.each(['en', 'ru', 'kz'] as const)('кожен ключ є мовою %s з підстановками оригіналу', (lang) => {
    const missing: string[] = [];
    const mismatched: string[] = [];

    for (const key of used) {
      const en = valueOf(key, 'en');
      const value = valueOf(key, lang);
      if (value === undefined || en === undefined) {
        missing.push(key);
        continue;
      }
      if (placeholders(value) !== placeholders(en)) mismatched.push(key);
      if (lang === 'en' && /[А-Яа-яЁёІіЇїЄєҚқҒғҮүҰұӨөҺһӘә]/.test(value)) mismatched.push(`${key} (кирилиця)`);
    }

    expect(missing, `немає ${lang}`).toEqual([]);
    expect(mismatched, `підстановки ${lang}`).toEqual([]);
  });
});
